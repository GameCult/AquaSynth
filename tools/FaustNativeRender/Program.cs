using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AquaSynth.Dsl;
using AquaSynth.Faust;

// Offline render of one Faust (.dsp) or AquaSynth (.aqua) source through the daemon's native libfaust path
// (AquaSynthPatchCompiler, -vec -lv 1) to a mono or multi-channel WAV. 48 kHz, 512-frame blocks.
// usage: FaustNativeRender <patch.dsp|patch.aqua> <out.wav> <seconds|auto> [-I <dir>] [--pcm16] [--mono|--stereo] [control=value ...]
const int Rate = 48000, Frames = 512;

var includeDirs = new List<string>();
var positional = new List<string>();
var wavFormat = AquaSynthWavFormat.Float32;
bool? forceStereo = null;

for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (arg == "-I")
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("missing directory after -I");
            return 2;
        }
        includeDirs.Add(args[++i]);
    }
    else if (arg.StartsWith("-I", StringComparison.Ordinal) && arg.Length > 2)
    {
        includeDirs.Add(arg[2..]);
    }
    else if (arg == "--pcm16")
    {
        wavFormat = AquaSynthWavFormat.Pcm16;
    }
    else if (arg == "--mono")
    {
        forceStereo = false;
    }
    else if (arg == "--stereo")
    {
        forceStereo = true;
    }
    else
    {
        positional.Add(arg);
    }
}

if (positional.Count < 3)
{
    Console.Error.WriteLine("usage: FaustNativeRender <patch.dsp|patch.aqua> <out.wav> <seconds|auto> [-I <dir>] [--pcm16] [--mono|--stereo] [control=value ...]");
    return 2;
}

var inputPath = Path.GetFullPath(positional[0]);
var outPath = Path.GetFullPath(positional[1]);
var durationArg = positional[2];
var controlArgs = positional.Skip(3).ToArray();

if (!File.Exists(inputPath))
{
    Console.Error.WriteLine($"INPUT NOT FOUND: {inputPath}");
    return 1;
}

// Discover ancestor lib/ directories automatically (user-supplied -I flags keep precedence).
var dir = Path.GetDirectoryName(inputPath);
while (!string.IsNullOrEmpty(dir))
{
    var candidateLib = Path.Combine(dir, "lib");
    if (Directory.Exists(candidateLib))
    {
        includeDirs.Add(candidateLib);
    }

    dir = Path.GetDirectoryName(dir);
}

var rawText = File.ReadAllText(inputPath);
var name = Path.GetFileNameWithoutExtension(inputPath);
string source;
SynthPatch? parsedPatch = null;

if (inputPath.EndsWith(".aqua", StringComparison.OrdinalIgnoreCase))
{
    parsedPatch = PatchScript.Parse(rawText);
    var export = FaustEmitter.Emit(parsedPatch, new FaustExportOptions(AquaSynthNativeCompiler.SafeFaustName(name), SampleRate: Rate));
    source = export.Source;
}
else
{
    source = rawText;
}

double seconds;
if (durationArg.Equals("auto", StringComparison.OrdinalIgnoreCase))
{
    if (parsedPatch?.DurationSeconds is { } explicitDur && explicitDur > 0)
    {
        seconds = explicitDur;
    }
    else if (parsedPatch is not null && parsedPatch.Voices.Count > 0)
    {
        seconds = parsedPatch.Voices.Max(v => v.Envelope.DurationSeconds + 0.08f);
    }
    else
    {
        seconds = 1.0;
    }
}
else
{
    seconds = double.Parse(durationArg, CultureInfo.InvariantCulture);
}

var total = Math.Max(1, (int)Math.Round(seconds * Rate));
Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

using var compiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(
    SampleRate: Rate,
    MaxRenderSeconds: (float)Math.Max(3.0, seconds + 1.0),
    LibrarySearchPaths: includeDirs));

if (!compiler.TryCompileSource(new AquaSynthCompileIdentity(name, name, ""), source, (float)total / Rate, out var patch0, out var cerr))
{
    Console.Error.WriteLine("COMPILE FAILED: " + cerr);
    return 1;
}

using var patch = patch0!;
var outCount = patch.Manifest.OutputCount;
if (outCount < 1)
{
    Console.Error.WriteLine($"expected at least 1 output, patch has {outCount}");
    return 1;
}

var ctl = new Dictionary<string, float>();
foreach (var spec in controlArgs)
{
    var eq = spec.IndexOf('=');
    if (eq <= 0)
    {
        Console.Error.WriteLine($"invalid control argument \"{spec}\"; expected key=value");
        return 2;
    }

    var key = spec[..eq];
    var hits = patch.ControlPaths.Where(p => p.TrimStart('/') == key.TrimStart('/') || p.EndsWith("/" + key.TrimStart('/'))).ToList();
    if (hits.Count != 1)
    {
        Console.Error.WriteLine($"control \"{key}\" matches {hits.Count} of: {string.Join(", ", patch.ControlPaths)}");
        return 1;
    }

    ctl[hits[0]] = float.Parse(spec[(eq + 1)..], CultureInfo.InvariantCulture);
}

using var stream = patch.CreateStreamingPatch();
var blockBuffers = new float[outCount][];
var ptrs = GC.AllocateArray<IntPtr>(outCount, pinned: true);
var pcm = new float[outCount][];
for (var ch = 0; ch < outCount; ch++)
{
    blockBuffers[ch] = GC.AllocateArray<float>(Frames, pinned: true);
    unsafe { ptrs[ch] = (IntPtr)Unsafe.AsPointer(ref blockBuffers[ch][0]); }
    pcm[ch] = new float[total];
}

var outP = Marshal.UnsafeAddrOfPinnedArrayElement(ptrs, 0);
for (var at = 0; at < total; at += Frames)
{
    var blockFrames = Math.Min(Frames, total - at);
    stream.ProcessBlock(Frames, IntPtr.Zero, outP, ctl);
    for (var ch = 0; ch < outCount; ch++)
    {
        Array.Copy(blockBuffers[ch], 0, pcm[ch], at, blockFrames);
    }
}

float[][] finalChannels;
if (forceStereo == false)
{
    var mono = new float[total];
    for (var i = 0; i < total; i++)
    {
        var sum = 0.0f;
        for (var ch = 0; ch < outCount; ch++)
        {
            sum += pcm[ch][i];
        }

        mono[i] = sum / outCount;
    }

    finalChannels = [mono];
}
else if (forceStereo == true)
{
    finalChannels = outCount >= 2 ? [pcm[0], pcm[1]] : [pcm[0], pcm[0]];
}
else
{
    finalChannels = pcm;
}

AquaSynthWavWriter.Write(outPath, finalChannels, Rate, wavFormat);
Console.WriteLine($"{outPath} channels={finalChannels.Length} frames={total} format={wavFormat} controls={ctl.Count}");
return 0;
