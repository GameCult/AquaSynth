using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AquaSynth.Dsl;

namespace AquaSynth.Faust;

public sealed record AquaSynthNativeOptions(
    int SampleRate = 44100,
    string? FaustHome = null,
    string? DspSourceDirectory = null,
    float MinRenderSeconds = 0.05f,
    float MaxRenderSeconds = 3.0f,
    string? FaustLibraryPath = null,
    IReadOnlyList<string>? LibrarySearchPaths = null);

public sealed record AquaSynthCompileIdentity(
    string Id,
    string FaustName,
    string Script,
    int Revision = 0)
{
    public string CompileKey => AquaSynthNativeCompiler.CompileKey(this);
}

public sealed record AquaSynthNativeManifest(
    string Id,
    string FaustName,
    string CompileKey,
    int Revision,
    int SampleRate,
    int InputCount,
    int OutputCount,
    int FrameCount,
    float DurationSeconds,
    double CompileMilliseconds,
    string FaustVersion,
    string FaustHome,
    string? DspSourcePath);

public sealed class AquaSynthCompiledPatch : IDisposable
{
    private readonly FaustNativeToolchain toolchain;
    private readonly IntPtr factory;
    private bool disposed;

    internal AquaSynthCompiledPatch(
        FaustNativeToolchain toolchain,
        IntPtr factory,
        AquaSynthNativeManifest manifest,
        IReadOnlyList<string> controlPaths,
        IReadOnlyList<string> probePaths,
        ControlSurfaceCatalog? controlSurfaceCatalog = null)
    {
        this.toolchain = toolchain;
        this.factory = factory;
        Manifest = manifest;
        ControlPaths = controlPaths;
        ProbePaths = probePaths;
        ControlSurfaces = controlSurfaceCatalog ?? new ControlSurfaceCatalog([]);
    }

    public AquaSynthNativeManifest Manifest { get; }

    public IReadOnlyList<string> ControlPaths { get; }

    public IReadOnlyList<string> ProbePaths { get; }

    public ControlSurfaceCatalog ControlSurfaces { get; }

    public IReadOnlyDictionary<string, float> ControlValuesAt(ControlSplineTimeline timeline, float timeSeconds)
    {
        var exported = ControlPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return timeline.ControlValuesAt(timeSeconds)
            .Where(pair => exported.Contains(pair.Key) || exported.Contains(pair.Key.TrimStart('/')))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    public float[] Render(float gain = 1.0f) => Render(null, gain);

    public float[][] RenderChannels(float gain = 1.0f) => RenderChannels(null, gain);

    public float[] RenderStereoInterleaved(float gain = 1.0f) => RenderStereoInterleaved(null, gain);

    public AquaSynthStreamingPatch CreateStreamingPatch()
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        return new AquaSynthStreamingPatch(toolchain, factory, Manifest);
    }

    public float[] Render(IReadOnlyDictionary<string, float>? controls, float gain = 1.0f)
    {
        var outputs = RenderRawChannels(controls);
        var mono = new float[Manifest.FrameCount];
        for (var index = 0; index < Manifest.FrameCount; index++)
        {
            var sample = 0.0f;
            for (var channel = 0; channel < Manifest.OutputCount; channel++)
            {
                sample += outputs[channel][index];
            }

            mono[index] = Math.Clamp(sample / Manifest.OutputCount * gain, -1.0f, 1.0f);
        }

        return mono;
    }

    public float[][] RenderChannels(IReadOnlyDictionary<string, float>? controls, float gain = 1.0f)
    {
        var outputs = RenderRawChannels(controls);
        for (var channel = 0; channel < outputs.Length; channel++)
        {
            var buf = outputs[channel];
            for (var index = 0; index < buf.Length; index++)
            {
                buf[index] = Math.Clamp(buf[index] * gain, -1.0f, 1.0f);
            }
        }

        return outputs;
    }

    public float[] RenderStereoInterleaved(IReadOnlyDictionary<string, float>? controls, float gain = 1.0f)
    {
        var outputs = RenderRawChannels(controls);
        var frames = Manifest.FrameCount;
        var interleaved = new float[frames * 2];
        var left = outputs[0];
        var right = outputs.Length >= 2 ? outputs[1] : outputs[0];
        for (var index = 0; index < frames; index++)
        {
            interleaved[index * 2] = Math.Clamp(left[index] * gain, -1.0f, 1.0f);
            interleaved[index * 2 + 1] = Math.Clamp(right[index] * gain, -1.0f, 1.0f);
        }

        return interleaved;
    }

    private float[][] RenderRawChannels(IReadOnlyDictionary<string, float>? controls)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        var dsp = toolchain.CreateInstance(factory);
        try
        {
            toolchain.InitInstance(dsp, Manifest.SampleRate);
            if (controls is not null)
            {
                toolchain.SetControls(dsp, controls);
            }

            var outputs = new float[Manifest.OutputCount][];
            var outputPointers = new IntPtr[Manifest.OutputCount];
            var handles = new GCHandle[Manifest.OutputCount];
            try
            {
                for (var channel = 0; channel < Manifest.OutputCount; channel++)
                {
                    outputs[channel] = new float[Manifest.FrameCount];
                    handles[channel] = GCHandle.Alloc(outputs[channel], GCHandleType.Pinned);
                    outputPointers[channel] = handles[channel].AddrOfPinnedObject();
                }

                var pointersHandle = GCHandle.Alloc(outputPointers, GCHandleType.Pinned);
                try
                {
                    toolchain.Compute(dsp, Manifest.FrameCount, IntPtr.Zero, pointersHandle.AddrOfPinnedObject());
                }
                finally
                {
                    pointersHandle.Free();
                }
            }
            finally
            {
                foreach (var handle in handles)
                {
                    if (handle.IsAllocated)
                    {
                        handle.Free();
                    }
                }
            }

            return outputs;
        }
        finally
        {
            toolchain.DeleteInstance(dsp);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        toolchain.DeleteFactory(factory);
        disposed = true;
    }
}

public sealed class AquaSynthStreamingPatch : IDisposable
{
    private readonly FaustNativeToolchain toolchain;
    private readonly IntPtr dsp;
    private readonly Dictionary<string, IntPtr> controlZones;
    private readonly Dictionary<string, IntPtr> probeZones;
    private bool disposed;

    internal AquaSynthStreamingPatch(
        FaustNativeToolchain toolchain,
        IntPtr factory,
        AquaSynthNativeManifest manifest)
    {
        this.toolchain = toolchain;
        Manifest = manifest;
        dsp = toolchain.CreateInstance(factory);
        try
        {
            toolchain.InitInstance(dsp, Manifest.SampleRate);
            var uiMap = toolchain.UiZones(dsp);
            controlZones = uiMap.Controls;
            probeZones = uiMap.Probes;
        }
        catch
        {
            toolchain.DeleteInstance(dsp);
            throw;
        }
    }

    public AquaSynthNativeManifest Manifest { get; }

    public int InputCount => Manifest.InputCount;

    public int OutputCount => Manifest.OutputCount;

    public IReadOnlyList<string> ProbePaths => probeZones.Keys.Order(StringComparer.Ordinal).ToArray();

    public void SetControls(IReadOnlyDictionary<string, float> controls)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        toolchain.SetControls(dsp, controls, controlZones);
    }

    public void Reset()
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        toolchain.InitInstance(dsp, Manifest.SampleRate);
    }

    public bool TryGetControlZone(string path, out IntPtr zone)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        if (string.IsNullOrEmpty(path))
        {
            zone = IntPtr.Zero;
            return false;
        }

        if (controlZones.TryGetValue(path, out zone) ||
            controlZones.TryGetValue(path.TrimStart('/'), out zone))
        {
            return zone != IntPtr.Zero;
        }

        zone = IntPtr.Zero;
        return false;
    }

    public void SetControlDirect(IntPtr zone, float value)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        if (zone == IntPtr.Zero)
        {
            throw new ArgumentException("Faust control zone pointer must be non-zero.", nameof(zone));
        }

        Marshal.WriteInt32(zone, BitConverter.SingleToInt32Bits(value));
    }

    public float ReadProbe(string path)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        if (!probeZones.TryGetValue(path, out var zone) &&
            !probeZones.TryGetValue(path.TrimStart('/'), out zone))
        {
            throw new ArgumentException($"Faust probe `{path}` was not exported by the compiled patch.", nameof(path));
        }

        var value = new float[1];
        Marshal.Copy(zone, value, 0, 1);
        return value[0];
    }

    public IReadOnlyDictionary<string, float> SnapshotProbes()
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        return probeZones
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair =>
            {
                var value = new float[1];
                Marshal.Copy(pair.Value, value, 0, 1);
                return value[0];
            }, StringComparer.Ordinal);
    }

    public void ProcessBlock(int frameCount, IntPtr inputChannelPointers, IntPtr outputChannelPointers, IReadOnlyDictionary<string, float>? controls = null)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        if (frameCount <= 0)
        {
            return;
        }

        if (controls is not null)
        {
            SetControls(controls);
        }

        toolchain.Compute(dsp, frameCount, inputChannelPointers, outputChannelPointers);
    }

    public void ProcessBlock(float[][] inputs, float[][] outputs, int frameCount, IReadOnlyDictionary<string, float>? controls = null)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        if (frameCount <= 0)
        {
            return;
        }

        ValidateManagedBlock(inputs, InputCount, frameCount, nameof(inputs));
        ValidateManagedBlock(outputs, OutputCount, frameCount, nameof(outputs));

        var inputPointers = new IntPtr[Math.Max(InputCount, 1)];
        var outputPointers = new IntPtr[Math.Max(OutputCount, 1)];
        var inputHandles = new GCHandle[InputCount];
        var outputHandles = new GCHandle[OutputCount];
        try
        {
            for (var channel = 0; channel < InputCount; channel++)
            {
                inputHandles[channel] = GCHandle.Alloc(inputs[channel], GCHandleType.Pinned);
                inputPointers[channel] = inputHandles[channel].AddrOfPinnedObject();
            }

            for (var channel = 0; channel < OutputCount; channel++)
            {
                outputHandles[channel] = GCHandle.Alloc(outputs[channel], GCHandleType.Pinned);
                outputPointers[channel] = outputHandles[channel].AddrOfPinnedObject();
            }

            var inputPointerHandle = GCHandle.Alloc(inputPointers, GCHandleType.Pinned);
            var outputPointerHandle = GCHandle.Alloc(outputPointers, GCHandleType.Pinned);
            try
            {
                ProcessBlock(
                    frameCount,
                    InputCount == 0 ? IntPtr.Zero : inputPointerHandle.AddrOfPinnedObject(),
                    outputPointerHandle.AddrOfPinnedObject(),
                    controls);
            }
            finally
            {
                inputPointerHandle.Free();
                outputPointerHandle.Free();
            }
        }
        finally
        {
            foreach (var handle in inputHandles)
            {
                if (handle.IsAllocated)
                {
                    handle.Free();
                }
            }

            foreach (var handle in outputHandles)
            {
                if (handle.IsAllocated)
                {
                    handle.Free();
                }
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        toolchain.DeleteInstance(dsp);
        disposed = true;
    }

    private static void ValidateManagedBlock(float[][] channels, int expectedChannels, int frameCount, string parameterName)
    {
        if (channels.Length < expectedChannels)
        {
            throw new ArgumentException($"Expected at least {expectedChannels} channels.", parameterName);
        }

        for (var channel = 0; channel < expectedChannels; channel++)
        {
            if (channels[channel].Length < frameCount)
            {
                throw new ArgumentException($"Channel {channel} has fewer than {frameCount} frames.", parameterName);
            }
        }
    }
}

public sealed class AquaSynthPatchCompiler : IDisposable
{
    private readonly AquaSynthNativeOptions options;
    private AquaSynthNativeCompiler? compiler;
    private string? loadError;
    private bool disposed;

    public AquaSynthPatchCompiler(AquaSynthNativeOptions? options = null)
    {
        this.options = options ?? new AquaSynthNativeOptions();
    }

    public string? LoadError => loadError;

    public bool IsReady => compiler is not null;

    public string? FaustVersion => compiler?.FaustVersion;

    public bool TryCompileScript(AquaSynthCompileIdentity identity, out AquaSynthCompiledPatch? patch, out string? error)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        patch = null;
        if (!EnsureCompiler(out error))
        {
            return false;
        }

        try
        {
            patch = compiler!.CompileScript(identity);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryCompileSource(
        AquaSynthCompileIdentity identity,
        string source,
        float durationSeconds,
        out AquaSynthCompiledPatch? patch,
        out string? error)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        patch = null;
        if (!EnsureCompiler(out error))
        {
            return false;
        }

        try
        {
            patch = compiler!.CompileSource(
                identity,
                AquaSynthNativeCompiler.SafeFaustName(identity.FaustName),
                source,
                durationSeconds);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryRenderScript(string name, string script, float gain, out float[] samples, out string? error)
    {
        samples = [];
        if (!TryCompileScript(new AquaSynthCompileIdentity(name, name, script), out var patch, out error))
        {
            return false;
        }

        using (patch)
        {
            samples = patch!.Render(gain);
            error = null;
            return true;
        }
    }

    public bool TryRenderScriptChannels(string name, string script, float gain, out float[][] channels, out string? error)
    {
        channels = [];
        if (!TryCompileScript(new AquaSynthCompileIdentity(name, name, script), out var patch, out error))
        {
            return false;
        }

        using (patch)
        {
            channels = patch!.RenderChannels(gain);
            error = null;
            return true;
        }
    }

    public bool TryRenderScriptStereoInterleaved(string name, string script, float gain, out float[] interleaved, out string? error)
    {
        interleaved = [];
        if (!TryCompileScript(new AquaSynthCompileIdentity(name, name, script), out var patch, out error))
        {
            return false;
        }

        using (patch)
        {
            interleaved = patch!.RenderStereoInterleaved(gain);
            error = null;
            return true;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        compiler?.Dispose();
        disposed = true;
    }

    private bool EnsureCompiler(out string? error)
    {
        if (compiler is not null)
        {
            error = null;
            return true;
        }

        if (loadError is not null)
        {
            error = loadError;
            return false;
        }

        if (AquaSynthNativeCompiler.TryLoad(out var loaded, out loadError, options))
        {
            compiler = loaded;
            error = null;
            return true;
        }

        error = loadError;
        return false;
    }
}

public sealed class AquaSynthNativeCompiler : IDisposable
{
    private readonly FaustNativeToolchain toolchain;
    private readonly AquaSynthNativeOptions options;
    private bool disposed;

    private AquaSynthNativeCompiler(FaustNativeToolchain toolchain, AquaSynthNativeOptions options)
    {
        this.toolchain = toolchain;
        this.options = options;
    }

    public string FaustVersion => toolchain.Version;

    public string FaustHome => toolchain.Home;

    public static bool TryLoad(out AquaSynthNativeCompiler? compiler, out string? error, AquaSynthNativeOptions? options = null)
    {
        options ??= new AquaSynthNativeOptions();
        compiler = null;
        if (!FaustNativeToolchain.TryLoad(options.FaustHome, options.FaustLibraryPath, out var toolchain, out error))
        {
            return false;
        }

        compiler = new AquaSynthNativeCompiler(toolchain!, options);
        return true;
    }

    public static bool TryRenderScript(
        string name,
        string script,
        float gain,
        out float[] samples,
        out string? error,
        AquaSynthNativeOptions? options = null)
    {
        using var session = new AquaSynthRenderSession(options);
        return session.TryRenderScript(name, script, gain, out samples, out error);
    }

    public static bool TryRenderScriptChannels(
        string name,
        string script,
        float gain,
        out float[][] channels,
        out string? error,
        AquaSynthNativeOptions? options = null)
    {
        using var session = new AquaSynthRenderSession(options);
        return session.TryRenderScriptChannels(name, script, gain, out channels, out error);
    }

    public static bool TryRenderScriptStereoInterleaved(
        string name,
        string script,
        float gain,
        out float[] interleaved,
        out string? error,
        AquaSynthNativeOptions? options = null)
    {
        using var session = new AquaSynthRenderSession(options);
        return session.TryRenderScriptStereoInterleaved(name, script, gain, out interleaved, out error);
    }

    public AquaSynthCompiledPatch CompileScript(AquaSynthCompileIdentity identity)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        var patch = PatchScript.Parse(identity.Script);
        var faustName = SafeFaustName(identity.FaustName);
        var export = FaustEmitter.Emit(patch, new FaustExportOptions(faustName, SampleRate: options.SampleRate));
        var duration = EstimateDuration(patch, options);
        var sourcePath = WriteDspSource(identity.Id, export.Source, options.DspSourceDirectory);
        return CompileSource(identity, faustName, export.Source, duration, sourcePath, ControlSurfaceCatalog.FromPatch(patch));
    }

    public AquaSynthCompiledPatch CompileSource(
        AquaSynthCompileIdentity identity,
        string faustName,
        string source,
        float durationSeconds,
        string? dspSourcePath = null,
        ControlSurfaceCatalog? controlSurfaceCatalog = null)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        var stopwatch = Stopwatch.StartNew();
        var argList = new List<string>();
        FaustLibrarySearchPaths.AppendIncludeArguments(argList, options.LibrarySearchPaths, toolchain.SharePath);
        argList.AddRange(["-single", "-ftz", "2", "-vec", "-lv", "1"]);
        using var args = new NativeStringArray(argList.ToArray());
        using var nativeName = new NativeUtf8String(faustName);
        using var nativeSource = new NativeUtf8String(source);
        using var target = new NativeUtf8String("");
        var errorBuffer = Marshal.AllocHGlobal(FaustNativeToolchain.ErrorBufferBytes);
        try
        {
            Span<byte> empty = stackalloc byte[FaustNativeToolchain.ErrorBufferBytes];
            Marshal.Copy(empty.ToArray(), 0, errorBuffer, FaustNativeToolchain.ErrorBufferBytes);
            var factory = toolchain.CreateFactoryFromString(
                nativeName.Pointer,
                nativeSource.Pointer,
                args.Count,
                args.Pointer,
                target.Pointer,
                errorBuffer,
                -1);
            if (factory == IntPtr.Zero)
            {
                var message = Marshal.PtrToStringUTF8(errorBuffer) ?? "unknown Faust compile failure";
                throw new InvalidOperationException(message.Trim());
            }

            var probe = toolchain.CreateInstance(factory);
            if (probe == IntPtr.Zero)
            {
                toolchain.DeleteFactory(factory);
                throw new InvalidOperationException("Faust compiled but failed to create a DSP instance.");
            }

            try
            {
                var inputs = Math.Max(toolchain.GetNumInputs(probe), 0);
                var outputs = Math.Max(toolchain.GetNumOutputs(probe), 1);
                var frames = Math.Max(1, (int)MathF.Ceiling(durationSeconds * options.SampleRate));
                var uiMap = toolchain.UiZones(probe);
                var controlPaths = uiMap.Controls.Keys.Order(StringComparer.Ordinal).ToArray();
                var probePaths = uiMap.Probes.Keys.Order(StringComparer.Ordinal).ToArray();
                stopwatch.Stop();
                var manifest = new AquaSynthNativeManifest(
                    identity.Id,
                    faustName,
                    CompileKey(identity),
                    identity.Revision,
                    options.SampleRate,
                    inputs,
                    outputs,
                    frames,
                    durationSeconds,
                    stopwatch.Elapsed.TotalMilliseconds,
                    toolchain.Version,
                    toolchain.Home,
                    dspSourcePath);
                return new AquaSynthCompiledPatch(toolchain, factory, manifest, controlPaths, probePaths, controlSurfaceCatalog);
            }
            finally
            {
                toolchain.DeleteInstance(probe);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(errorBuffer);
        }
    }

    public static string CompileKey(AquaSynthCompileIdentity identity) =>
        NetStandard21Compat.Sha256Hex($"{identity.Revision}\n{identity.FaustName}\n{identity.Script}");

    public static string SafeFaustName(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray();
        var name = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(name) ? "aquasynth_patch" : name;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        toolchain.Dispose();
        disposed = true;
    }

    private static float EstimateDuration(SynthPatch patch, AquaSynthNativeOptions options)
    {
        var duration = patch.DurationSeconds is { } explicitDuration && explicitDuration > 0
            ? explicitDuration
            : patch.Voices.Count == 0
                ? options.MinRenderSeconds
                : patch.Voices.Max(voice => voice.Envelope.DurationSeconds + 0.08f);
        return Math.Clamp(duration, options.MinRenderSeconds, Math.Max(options.MinRenderSeconds, options.MaxRenderSeconds));
    }

    private static string? WriteDspSource(string patchId, string source, string? outputRoot)
    {
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return null;
        }

        Directory.CreateDirectory(outputRoot);
        var path = Path.Combine(outputRoot, $"{StoreFileName.From(patchId)}.dsp");
        File.WriteAllText(path, source);
        return path;
    }
}

public static class AquaSynthFaustToolchain
{
    public const string LibraryOverrideVariable = "AQUASYNTH_FAUST_LIBRARY";

    public static string[] LibraryFileNames =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["libfaust.dll", "faust.dll"]
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? ["libfaust.dylib"]
        : ["libfaust.so"];

    public static string? Find(string? preferredHome = null)
    {
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var candidates = new[]
        {
            preferredHome,
            Environment.GetEnvironmentVariable("AQUASYNTH_FAUST_HOME"),
            Environment.GetEnvironmentVariable("AQUARIUM_FAUST_HOME"),
            Path.Combine(AppContext.BaseDirectory, "Tools", "Faust"),
            isWindows ? @"C:\Program Files\Faust" : "/usr/local",
            isWindows ? null : "/usr"
        };

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var root = Path.GetFullPath(candidate);
            if (FindLibrary(root) is not null &&
                Directory.Exists(Path.Combine(root, "share", "faust")))
            {
                return root;
            }
        }

        return null;
    }

    public static string? FindLibrary(string home) =>
        LibraryFileNames
            .Select(name => Path.Combine(home, "lib", name))
            .FirstOrDefault(File.Exists);

    /// <summary>Explicit library file: the argument wins over AQUASYNTH_FAUST_LIBRARY. Null when neither is set.</summary>
    public static string? LibraryOverride(string? explicitPath)
    {
        var path = !string.IsNullOrWhiteSpace(explicitPath)
            ? explicitPath
            : Environment.GetEnvironmentVariable(LibraryOverrideVariable);
        return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
    }
}

internal sealed class FaustNativeToolchain : IDisposable
{
    public const int ErrorBufferBytes = 4096;

    private readonly IntPtr library;
    private readonly DeleteFactoryFn deleteFactory;
    private readonly CreateInstanceFn createInstance;
    private readonly DeleteInstanceFn deleteInstance;
    private readonly InitInstanceFn initInstance;
    private readonly ComputeInstanceFn computeInstance;
    private readonly GetNumInputsFn getNumInputs;
    private readonly GetNumOutputsFn getNumOutputs;
    private readonly BuildUserInterfaceFn buildUserInterface;
    private readonly StartFactoriesFn startFactories;
    private readonly StopFactoriesFn stopFactories;
    private bool disposed;

    private FaustNativeToolchain(IntPtr library, string home, string version, string sharePath)
    {
        this.library = library;
        Home = home;
        Version = version;
        SharePath = sharePath;
        CreateFactoryFromString = Export<CreateFactoryFromStringFn>("createCDSPFactoryFromString");
        deleteFactory = Export<DeleteFactoryFn>("deleteCDSPFactory");
        createInstance = Export<CreateInstanceFn>("createCDSPInstance");
        deleteInstance = Export<DeleteInstanceFn>("deleteCDSPInstance");
        initInstance = Export<InitInstanceFn>("initCDSPInstance");
        computeInstance = Export<ComputeInstanceFn>("computeCDSPInstance");
        getNumInputs = Export<GetNumInputsFn>("getNumInputsCDSPInstance");
        getNumOutputs = Export<GetNumOutputsFn>("getNumOutputsCDSPInstance");
        buildUserInterface = Export<BuildUserInterfaceFn>("buildUserInterfaceCDSPInstance");
        startFactories = Export<StartFactoriesFn>("startMTDSPFactories");
        stopFactories = Export<StopFactoriesFn>("stopMTDSPFactories");
        _ = startFactories();
    }

    public string Home { get; }

    public string Version { get; }

    public string SharePath { get; }

    public CreateFactoryFromStringFn CreateFactoryFromString { get; }

    public static bool TryLoad(string? preferredHome, string? libraryPath, out FaustNativeToolchain? toolchain, out string? error)
    {
        toolchain = null;
        error = null;
        var dllPath = AquaSynthFaustToolchain.LibraryOverride(libraryPath);
        string home;
        if (dllPath is not null)
        {
            if (!File.Exists(dllPath))
            {
                error = $"Faust library override not found at {dllPath}.";
                return false;
            }

            // lib/<file> under a prefix; an explicit home still wins for share/faust.
            home = !string.IsNullOrWhiteSpace(preferredHome)
                ? Path.GetFullPath(preferredHome)
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(dllPath)!, ".."));
            if (!Directory.Exists(Path.Combine(home, "share", "faust")))
            {
                error = $"Faust share directory not found at {Path.Combine(home, "share", "faust")}; set FaustHome to the prefix that holds share/faust.";
                return false;
            }
        }
        else
        {
            var found = AquaSynthFaustToolchain.Find(preferredHome);
            if (found is null)
            {
                error = $"Faust toolchain not found. Expected {string.Join(" or ", AquaSynthFaustToolchain.LibraryFileNames)} under <home>/lib with <home>/share/faust, where home is Tools{Path.DirectorySeparatorChar}Faust beside the app, AQUASYNTH_FAUST_HOME, AQUARIUM_FAUST_HOME, or the platform default; or set {AquaSynthFaustToolchain.LibraryOverrideVariable}.";
                return false;
            }

            home = found;
            dllPath = AquaSynthFaustToolchain.FindLibrary(home)!;
        }

        var binPath = Path.Combine(home, "bin");
        var libPath = Path.GetDirectoryName(dllPath)!;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, [libPath, binPath, path]));

        try
        {
            var library = NativeLibraryCompat.Load(dllPath);
            var getVersion = Marshal.GetDelegateForFunctionPointer<GetVersion>(NativeLibraryCompat.GetExport(library, "getCLibFaustVersion"));
            var version = Marshal.PtrToStringUTF8(getVersion()) ?? "unknown";
            toolchain = new FaustNativeToolchain(library, home, version, Path.Combine(home, "share", "faust"));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public IntPtr CreateInstance(IntPtr factory)
    {
        var dsp = createInstance(factory);
        if (dsp == IntPtr.Zero)
        {
            throw new InvalidOperationException("failed to create Faust DSP instance");
        }

        return dsp;
    }

    public void DeleteFactory(IntPtr factory) => _ = deleteFactory(factory);

    public void DeleteInstance(IntPtr dsp) => deleteInstance(dsp);

    public void InitInstance(IntPtr dsp, int sampleRate) => initInstance(dsp, sampleRate);

    public void Compute(IntPtr dsp, int count, IntPtr inputs, IntPtr outputs) => computeInstance(dsp, count, inputs, outputs);

    public int GetNumInputs(IntPtr dsp) => getNumInputs(dsp);

    public int GetNumOutputs(IntPtr dsp) => getNumOutputs(dsp);

    public IReadOnlyList<string> ControlPaths(IntPtr dsp) =>
        UiZones(dsp).Controls.Keys.Order(StringComparer.Ordinal).ToArray();

    public FaustUiZoneMap UiZones(IntPtr dsp) => BuildUiZoneMap(dsp);

    public Dictionary<string, IntPtr> ControlZones(IntPtr dsp) => UiZones(dsp).Controls;

    public void SetControls(IntPtr dsp, IReadOnlyDictionary<string, float> controls)
    {
        SetControls(dsp, controls, ControlZones(dsp));
    }

    public void SetControls(IntPtr dsp, IReadOnlyDictionary<string, float> controls, IReadOnlyDictionary<string, IntPtr> map)
    {
        // Dictionary's struct enumerator avoids boxing one through the interface on every audio block.
        if (controls is Dictionary<string, float> dictionary)
        {
            foreach (var (path, value) in dictionary)
            {
                WriteControl(map, path, value);
            }

            return;
        }

        foreach (var (path, value) in controls)
        {
            WriteControl(map, path, value);
        }
    }

    private static void WriteControl(IReadOnlyDictionary<string, IntPtr> map, string path, float value)
    {
        if (!map.TryGetValue(path, out var zone) &&
            !map.TryGetValue(path.TrimStart('/'), out zone))
        {
            throw new ArgumentException($"Faust control `{path}` was not exported by the compiled patch.", "controls");
        }

        Marshal.WriteInt32(zone, BitConverter.SingleToInt32Bits(value));
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        stopFactories();
        NativeLibraryCompat.Free(library);
        disposed = true;
    }

    private T Export<T>(string name)
        where T : Delegate
    {
        return Marshal.GetDelegateForFunctionPointer<T>(NativeLibraryCompat.GetExport(library, name));
    }

    private FaustUiZoneMap BuildUiZoneMap(IntPtr dsp)
    {
        var collector = new FaustControlCollector();
        var handle = GCHandle.Alloc(collector);
        try
        {
            var glue = FaustUiGlue.Create(GCHandle.ToIntPtr(handle));
            buildUserInterface(dsp, ref glue);
            return new FaustUiZoneMap(collector.Controls, collector.Probes);
        }
        finally
        {
            handle.Free();
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetVersion();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr CreateFactoryFromStringFn(IntPtr name, IntPtr content, int argc, IntPtr argv, IntPtr target, IntPtr error, int optLevel);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate bool DeleteFactoryFn(IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateInstanceFn(IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DeleteInstanceFn(IntPtr dsp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void InitInstanceFn(IntPtr dsp, int sampleRate);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ComputeInstanceFn(IntPtr dsp, int count, IntPtr inputs, IntPtr outputs);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetNumInputsFn(IntPtr dsp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetNumOutputsFn(IntPtr dsp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BuildUserInterfaceFn(IntPtr dsp, ref FaustUiGlue glue);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate bool StartFactoriesFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StopFactoriesFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OpenBoxFn(IntPtr ui, IntPtr label);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CloseBoxFn(IntPtr ui);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AddButtonFn(IntPtr ui, IntPtr label, IntPtr zone);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AddSliderFn(IntPtr ui, IntPtr label, IntPtr zone, float init, float min, float max, float step);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AddBargraphFn(IntPtr ui, IntPtr label, IntPtr zone, float min, float max);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AddSoundfileFn(IntPtr ui, IntPtr label, IntPtr url, IntPtr sfZone);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DeclareFn(IntPtr ui, IntPtr zone, IntPtr key, IntPtr value);

    [StructLayout(LayoutKind.Sequential)]
    private struct FaustUiGlue
    {
        public IntPtr UiInterface;
        public OpenBoxFn OpenTabBox;
        public OpenBoxFn OpenHorizontalBox;
        public OpenBoxFn OpenVerticalBox;
        public CloseBoxFn CloseBox;
        public AddButtonFn AddButton;
        public AddButtonFn AddCheckButton;
        public AddSliderFn AddVerticalSlider;
        public AddSliderFn AddHorizontalSlider;
        public AddSliderFn AddNumEntry;
        public AddBargraphFn AddHorizontalBargraph;
        public AddBargraphFn AddVerticalBargraph;
        public AddSoundfileFn AddSoundfile;
        public DeclareFn Declare;

        public static FaustUiGlue Create(IntPtr ui) =>
            new()
            {
                UiInterface = ui,
                OpenTabBox = NoOpenBox,
                OpenHorizontalBox = NoOpenBox,
                OpenVerticalBox = NoOpenBox,
                CloseBox = NoCloseBox,
                AddButton = AddControl,
                AddCheckButton = AddControl,
                AddVerticalSlider = AddControl,
                AddHorizontalSlider = AddControl,
                AddNumEntry = AddControl,
                AddHorizontalBargraph = AddProbe,
                AddVerticalBargraph = AddProbe,
                AddSoundfile = NoSoundfile,
                Declare = NoDeclare
            };
    }

    private sealed class FaustControlCollector
    {
        public Dictionary<string, IntPtr> Controls { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, IntPtr> Probes { get; } = new(StringComparer.Ordinal);

        public void AddControl(IntPtr label, IntPtr zone) => Add(Controls, label, zone);

        public void AddProbe(IntPtr label, IntPtr zone) => Add(Probes, label, zone);

        private static void Add(Dictionary<string, IntPtr> zones, IntPtr label, IntPtr zone)
        {
            var path = Marshal.PtrToStringUTF8(label);
            if (!string.IsNullOrWhiteSpace(path))
            {
                zones[path] = zone;
            }
        }
    }

    public sealed record FaustUiZoneMap(Dictionary<string, IntPtr> Controls, Dictionary<string, IntPtr> Probes);

    private static FaustControlCollector Collector(IntPtr ui) =>
        (FaustControlCollector)GCHandle.FromIntPtr(ui).Target!;

    private static void NoOpenBox(IntPtr ui, IntPtr label) { }
    private static void NoCloseBox(IntPtr ui) { }
    private static void AddControl(IntPtr ui, IntPtr label, IntPtr zone) => Collector(ui).AddControl(label, zone);
    private static void AddControl(IntPtr ui, IntPtr label, IntPtr zone, float init, float min, float max, float step) => Collector(ui).AddControl(label, zone);
    private static void AddProbe(IntPtr ui, IntPtr label, IntPtr zone, float min, float max) => Collector(ui).AddProbe(label, zone);
    private static void NoSoundfile(IntPtr ui, IntPtr label, IntPtr url, IntPtr sfZone) { }
    private static void NoDeclare(IntPtr ui, IntPtr zone, IntPtr key, IntPtr value) { }
}

internal static class NativeLibraryCompat
{
    public static IntPtr Load(string libraryPath)
    {
#if NETSTANDARD2_1
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            const uint LoadWithAlteredSearchPath = 0x00000008;
            var handle = LoadLibraryExW(libraryPath, IntPtr.Zero, LoadWithAlteredSearchPath);
            if (handle == IntPtr.Zero)
            {
                handle = LoadLibraryExW(libraryPath, IntPtr.Zero, 0);
            }

            if (handle == IntPtr.Zero)
            {
                throw new DllNotFoundException($"Failed to load native library '{libraryPath}' (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            return handle;
        }

        const int RtldNow = 2;
        var posixHandle = DlOpen(libraryPath, RtldNow);
        if (posixHandle == IntPtr.Zero)
        {
            var message = DlError();
            throw new DllNotFoundException($"Failed to load native library '{libraryPath}': {message ?? "unknown dlopen error"}.");
        }

        return posixHandle;
#else
        return NativeLibrary.Load(libraryPath);
#endif
    }

    public static IntPtr GetExport(IntPtr handle, string name)
    {
#if NETSTANDARD2_1
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var export = GetProcAddress(handle, name);
            if (export == IntPtr.Zero)
            {
                throw new EntryPointNotFoundException($"Native export '{name}' was not found (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            return export;
        }

        var posixExport = DlSym(handle, name);
        if (posixExport == IntPtr.Zero)
        {
            var message = DlError();
            throw new EntryPointNotFoundException($"Native export '{name}' was not found: {message ?? "unknown dlsym error"}.");
        }

        return posixExport;
#else
        return NativeLibrary.GetExport(handle, name);
#endif
    }

    public static void Free(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

#if NETSTANDARD2_1
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            _ = FreeLibrary(handle);
        }
        else
        {
            _ = DlClose(handle);
        }
#else
        NativeLibrary.Free(handle);
#endif
    }

#if NETSTANDARD2_1
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport("kernel32.dll", EntryPoint = "FreeLibrary", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr hLibModule);

    [DllImport("libdl.so.2", EntryPoint = "dlopen")]
    private static extern IntPtr DlOpenLinux2(string filename, int flags);

    [DllImport("libdl.so.2", EntryPoint = "dlsym")]
    private static extern IntPtr DlSymLinux2(IntPtr handle, string symbol);

    [DllImport("libdl.so.2", EntryPoint = "dlclose")]
    private static extern int DlCloseLinux2(IntPtr handle);

    [DllImport("libdl.so.2", EntryPoint = "dlerror")]
    private static extern IntPtr DlErrorLinux2();

    [DllImport("libdl", EntryPoint = "dlopen")]
    private static extern IntPtr DlOpenFallback(string filename, int flags);

    [DllImport("libdl", EntryPoint = "dlsym")]
    private static extern IntPtr DlSymFallback(IntPtr handle, string symbol);

    [DllImport("libdl", EntryPoint = "dlclose")]
    private static extern int DlCloseFallback(IntPtr handle);

    [DllImport("libdl", EntryPoint = "dlerror")]
    private static extern IntPtr DlErrorFallback();

    private static bool useLibDlFallback;

    private static IntPtr DlOpen(string filename, int flags)
    {
        if (!useLibDlFallback)
        {
            try
            {
                return DlOpenLinux2(filename, flags);
            }
            catch (DllNotFoundException)
            {
                useLibDlFallback = true;
            }
        }

        return DlOpenFallback(filename, flags);
    }

    private static IntPtr DlSym(IntPtr handle, string symbol) =>
        useLibDlFallback ? DlSymFallback(handle, symbol) : DlSymLinux2(handle, symbol);

    private static int DlClose(IntPtr handle) =>
        useLibDlFallback ? DlCloseFallback(handle) : DlCloseLinux2(handle);

    private static string? DlError()
    {
        var ptr = useLibDlFallback ? DlErrorFallback() : DlErrorLinux2();
        return ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr);
    }
#endif
}

internal sealed class NativeUtf8String : IDisposable
{
    public NativeUtf8String(string value)
    {
#if NETSTANDARD2_1
        var bytes = Encoding.UTF8.GetBytes(value);
        Pointer = Marshal.AllocCoTaskMem(bytes.Length + 1);
        Marshal.Copy(bytes, 0, Pointer, bytes.Length);
        Marshal.WriteByte(Pointer, bytes.Length, 0);
#else
        Pointer = Marshal.StringToCoTaskMemUTF8(value);
#endif
    }

    public IntPtr Pointer { get; }

    public void Dispose()
    {
        if (Pointer != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(Pointer);
        }
    }
}

public sealed class AquaSynthRenderSession : IDisposable
{
    private readonly AquaSynthPatchCompiler compiler;
    private bool disposed;

    public AquaSynthRenderSession(AquaSynthNativeOptions? options = null)
    {
        compiler = new AquaSynthPatchCompiler(options);
    }

    public string? LoadError => compiler.LoadError;

    public bool IsReady => compiler.IsReady;

    public string? FaustVersion => compiler.FaustVersion;

    public bool TryCompileScript(AquaSynthCompileIdentity identity, out AquaSynthCompiledPatch? patch, out string? error)
    {
        NetStandard21Compat.ThrowIfDisposed(disposed, this);
        return compiler.TryCompileScript(identity, out patch, out error);
    }

    public bool TryRenderScript(string name, string script, float gain, out float[] samples, out string? error)
    {
        samples = [];
        if (!TryCompileScript(new AquaSynthCompileIdentity(name, name, script), out var patch, out error))
        {
            return false;
        }

        using (patch)
        {
            samples = patch!.Render(gain);
            error = null;
            return true;
        }
    }

    public bool TryRenderScriptChannels(string name, string script, float gain, out float[][] channels, out string? error)
    {
        channels = [];
        if (!TryCompileScript(new AquaSynthCompileIdentity(name, name, script), out var patch, out error))
        {
            return false;
        }

        using (patch)
        {
            channels = patch!.RenderChannels(gain);
            error = null;
            return true;
        }
    }

    public bool TryRenderScriptStereoInterleaved(string name, string script, float gain, out float[] interleaved, out string? error)
    {
        interleaved = [];
        if (!TryCompileScript(new AquaSynthCompileIdentity(name, name, script), out var patch, out error))
        {
            return false;
        }

        using (patch)
        {
            interleaved = patch!.RenderStereoInterleaved(gain);
            error = null;
            return true;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        compiler.Dispose();
        disposed = true;
    }
}

internal sealed class NativeStringArray : IDisposable
{
    private readonly NativeUtf8String[] strings;
    private readonly GCHandle handle;

    public NativeStringArray(IReadOnlyList<string> values)
    {
        strings = values.Select(value => new NativeUtf8String(value)).ToArray();
        var pointers = strings.Select(value => value.Pointer).ToArray();
        Count = pointers.Length;
        handle = GCHandle.Alloc(pointers, GCHandleType.Pinned);
        Pointer = handle.AddrOfPinnedObject();
    }

    public int Count { get; }

    public IntPtr Pointer { get; }

    public void Dispose()
    {
        if (handle.IsAllocated)
        {
            handle.Free();
        }

        foreach (var value in strings)
        {
            value.Dispose();
        }
    }
}
