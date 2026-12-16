using AquaSynth.Dsl;
using AquaSynth.Faust;

namespace AquaSynth.Dsl.Tests;

[Collection("NativeFaust")]
public sealed class HavenMechanicalKitTests
{
    [Fact]
    public void MultilineWithBlocksAndFaustDelayOperatorsSurviveStatementScanningAndEmit()
    {
        const string script = """
            // Leading C-style comment with unbalanced ( and {
            /* Block comment with ; and ' quotes */
            patch channels=2 duration=0.25
            param /mix/wet default=0.5 min=0.0 max=1.0
            param /mix/delay_s default=0.002 min=0.0005 max=0.01 rate=instant

            fn delayed_tap(x) = y
            with {
                // Uses Faust 1-sample delay ' and delay @ N
                d = int(@/mix/delay_s * ma.SR);
                diff = x - x';
                y = diff @ d;
            }

            sig pan_l = os.osc(220.0) * @/mix/wet
            sig pan_r = delayed_tap(os.osc(330.0))

            output = (pan_l, pan_r)
                : (*(0.5), *(0.5))
            """;

        var patch = PatchScript.Parse(script);
        Assert.True(patch.HasOutput);
        Assert.Equal(2, patch.OutputChannels);
        Assert.Equal(0.25f, patch.DurationSeconds);

        var export = FaustEmitter.Emit(patch, new FaustExportOptions("multiline_test", SampleRate: 48000));
        Assert.Empty(export.Warnings);
        Assert.Contains("x - x';", export.Source);
        Assert.Contains("diff @ d;", export.Source);
        Assert.Contains("with {", export.Source);
        Assert.Contains("smoo_init(hslider(\"/mix/wet\"", export.Source);
        Assert.DoesNotContain("smoo_init(hslider(\"/mix/delay_s\"", export.Source);
        Assert.DoesNotContain("softclip(", export.Source);
    }

    [Fact]
    public void SmooInitProvidesInstantSampleZeroOnsetForDspParameters()
    {
        const string script = """
            patch channels=1 duration=0.05
            param /test/level default=0.8 min=0.0 max=1.0
            output = @/test/level
            """;

        using var compiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(SampleRate: 48000, MinRenderSeconds: 0.05f));
        if (!compiler.TryCompileScript(new AquaSynthCompileIdentity("smoo_init_t0", "smoo_init_t0", script), out var patch, out var error))
        {
            if (IsToolchainMissing(error)) return;
            Assert.Fail($"Compile failed: {error}");
        }

        using (patch)
        {
            var samples = patch!.Render();
            Assert.NotEmpty(samples);
            Assert.InRange(samples[0], 0.799f, 0.801f);
        }
    }

    [Fact]
    public void TriggerButtonAndAtParamBindWithoutSpuriousWarningsAndRespondAtRuntime()
    {
        const string script = """
            patch channels=1 duration=0.1
            trigger trig path=/trigger
            param /weapon/gain default=0.5 min=0.0 max=2.0 rate=instant
            sig env = +(trig) ~ *(0.995)
            output = env * @/weapon/gain
            """;

        var patch = PatchScript.Parse(script);
        var export = FaustEmitter.Emit(patch, new FaustExportOptions("trig_test", SampleRate: 48000));
        Assert.DoesNotContain(export.Warnings, w => w.Contains("declared but not bound", StringComparison.OrdinalIgnoreCase));

        using var compiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(SampleRate: 48000, MinRenderSeconds: 0.1f));
        if (!compiler.TryCompileScript(new AquaSynthCompileIdentity("trig_runtime", "trig_runtime", script), out var compiled, out var error))
        {
            if (IsToolchainMissing(error)) return;
            Assert.Fail($"Compile failed: {error}");
        }

        using (compiled)
        {
            Assert.Contains("trigger", compiled!.ControlPaths);
            Assert.Contains("weapon/gain", compiled.ControlPaths);

            var quiet = compiled.Render(new Dictionary<string, float> { ["/weapon/gain"] = 0.15f });
            var loud = compiled.Render(new Dictionary<string, float> { ["/weapon/gain"] = 0.90f });
            Assert.True(loud[0] > quiet[0] * 5.0f, $"Expected /weapon/gain control scaling (quiet={quiet[0]}, loud={loud[0]}).");
        }
    }

    [Fact]
    public void LibrarySearchPathsAndEnvironmentVariableResolveCustomFaustLibraries()
    {
        var libDir = Path.Combine(RepositoryRoot(), "lib");
        const string script = """
            patch channels=2 duration=0.2
            lib sq="stage_seq.lib"
            lib fx="space.lib"
            trigger trig path=/trigger
            sig imp = sq.exp_decay(0.02, trig)
            output = (imp * 0.4, imp * 0.2) : fx.stereo_width(1.2)
            """;

        using var explicitCompiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(
            SampleRate: 48000,
            LibrarySearchPaths: [libDir]));
        if (!explicitCompiler.TryCompileScript(new AquaSynthCompileIdentity("lib_explicit", "lib_explicit", script), out var patch1, out var error1))
        {
            if (IsToolchainMissing(error1)) return;
            Assert.Fail($"Explicit LibrarySearchPaths compile failed: {error1}");
        }

        using (patch1)
        {
            var channels = patch1!.RenderChannels();
            Assert.Equal(2, channels.Length);
            Assert.NotEqual(channels[0][0], channels[1][0]);
        }

        var prevEnv = Environment.GetEnvironmentVariable("AQUASYNTH_LIB_PATH");
        try
        {
            Environment.SetEnvironmentVariable("AQUASYNTH_LIB_PATH", libDir);
            using var envCompiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(SampleRate: 48000));
            var ok = envCompiler.TryRenderScriptStereoInterleaved("lib_env", script, 1.0f, out var interleaved, out var error2);
            Assert.True(ok, error2);
            Assert.True(interleaved.Length > 0 && interleaved.Length % 2 == 0);
            Assert.NotEqual(interleaved[0], interleaved[1]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AQUASYNTH_LIB_PATH", prevEnv);
        }
    }

    [Fact]
    public void AquaThrusterPortMatchesReferenceThrusterDsp()
    {
        var root = RepositoryRoot();
        var dspSource = File.ReadAllText(Path.Combine(root, "patches", "thruster", "thruster.dsp"));

        const string aquaThruster = """
            patch channels=1 duration=0.5
            param /rpm default=1200 min=300 max=6000 step=1 rate=instant
            sig rpm = @/rpm : si.smooth(ba.tau2pole(0.2))
            sig load = (rpm - 300) / 5700
            sig shaft = 28 + rpm * 0.025
            sig wander = no.noise : fi.lowpass(2, 5) : *(0.35)
            sig f0 = shaft * (1 + 0.04 * wander)
            sig rumble = (os.sawtooth(f0) + 0.7 * os.square(f0 * 0.5)) : fi.lowpass(3, 60 + 2.5 * shaft + 140 * (1 - load))
            sig chop = 0.5 + 0.5 * os.osc(f0 * 3) ^ 2
            sig rasp = no.noise : fi.resonbp(700 + rpm * 0.6, 1.5, 1) : *(chop)
            fn mode(f, q) = no.noise : fi.resonbp(f, q, 1)
            sig rattle = (mode(173, 20) * (0.3 + 0.7 * load) + 0.8 * mode(311, 18) + 0.6 * mode(467, 16) + 0.4 * mode(1130, 14)) * (0.015 + 0.985 * load ^ 2) * 3 : *(4) : ma.tanh : /(4)
            sig mix = rumble * (0.5 + 0.5 * load) + rasp * (0.05 + 1.75 * load) + rattle
            output = mix * (0.4 + 0.6 * load) * (0.9 - 0.5 * load) : ma.tanh : *(0.425)
            """;

        using var compiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(SampleRate: 48000, MaxRenderSeconds: 1.0f));
        if (!compiler.TryCompileSource(new AquaSynthCompileIdentity("thruster_dsp", "thruster_dsp", dspSource), dspSource, 0.5f, out var refPatch, out var refErr))
        {
            if (IsToolchainMissing(refErr)) return;
            Assert.Fail($"thruster.dsp compile failed: {refErr}");
        }

        Assert.True(compiler.TryCompileScript(new AquaSynthCompileIdentity("thruster_aqua", "thruster_aqua", aquaThruster), out var aquaPatch, out var aquaErr), aquaErr);

        using (refPatch)
        using (aquaPatch)
        {
            var refSamples = refPatch!.Render(new Dictionary<string, float> { ["rpm"] = 2400f });
            var aquaSamples = aquaPatch!.Render(new Dictionary<string, float> { ["/rpm"] = 2400f });
            Assert.Equal(refSamples.Length, aquaSamples.Length);

            var refRms = Rms(refSamples);
            var aquaRms = Rms(aquaSamples);
            Assert.InRange(MathF.Abs(refRms - aquaRms), 0f, 0.02f);
        }
    }

    [Theory]
    [InlineData("patches/haven/erml_laser.aqua", 1.12f)]
    [InlineData("patches/haven/heavy_gauss.aqua", 4.80f)]
    [InlineData("patches/haven/heavy_reload.aqua", 1.25f)]
    public void HavenMechanicalPatchesCompileAndRenderCleanStereoAudio(string relativePath, float expectedDuration)
    {
        var root = RepositoryRoot();
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var libDir = Path.Combine(root, "lib");
        var script = File.ReadAllText(fullPath);

        var parsed = PatchScript.Parse(script);
        Assert.True(parsed.HasOutput);
        Assert.Equal(2, parsed.OutputChannels);
        Assert.Equal(expectedDuration, parsed.DurationSeconds);

        var export = FaustEmitter.Emit(parsed, new FaustExportOptions(Path.GetFileNameWithoutExtension(fullPath), SampleRate: 48000));
        Assert.DoesNotContain(export.Warnings, w => w.Contains("declared but not bound", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("softclip(", export.Source, StringComparison.Ordinal);

        using var compiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(
            SampleRate: 48000,
            MaxRenderSeconds: 6.0f,
            LibrarySearchPaths: [libDir]));
        if (!compiler.TryCompileScript(new AquaSynthCompileIdentity(relativePath, Path.GetFileNameWithoutExtension(fullPath), script), out var compiled, out var error))
        {
            if (IsToolchainMissing(error)) return;
            Assert.Fail($"Native compile failed for {relativePath}: {error}");
        }

        using (compiled)
        {
            Assert.Equal(2, compiled!.Manifest.OutputCount);
            Assert.Equal((int)MathF.Ceiling(expectedDuration * 48000), compiled.Manifest.FrameCount);

            var channels = compiled.RenderChannels();
            Assert.Equal(2, channels.Length);
            var left = channels[0];
            var right = channels[1];
            Assert.Equal(compiled.Manifest.FrameCount, left.Length);
            Assert.Equal(compiled.Manifest.FrameCount, right.Length);

            var peakL = 0f;
            var peakR = 0f;
            var maxStereoDiff = 0f;
            for (var i = 0; i < left.Length; i++)
            {
                Assert.True(float.IsFinite(left[i]) && float.IsFinite(right[i]), $"Non-finite sample at {i} in {relativePath}");
                peakL = MathF.Max(peakL, MathF.Abs(left[i]));
                peakR = MathF.Max(peakR, MathF.Abs(right[i]));
                maxStereoDiff = MathF.Max(maxStereoDiff, MathF.Abs(left[i] - right[i]));
            }

            var peak = MathF.Max(peakL, peakR);
            Assert.InRange(peak, 0.15f, 0.99f);
            Assert.True(maxStereoDiff > 0.01f, $"Expected distinct L/R stereo image in {relativePath}, got maxDiff={maxStereoDiff}");
            Assert.True(Rms(left) > 0.01f && Rms(right) > 0.01f);

            var mono = compiled.Render();
            var interleaved = compiled.RenderStereoInterleaved();
            Assert.Equal(left.Length, mono.Length);
            Assert.Equal(left.Length * 2, interleaved.Length);

            var wavPath = Path.Combine(Path.GetTempPath(), $"haven-kit-{Guid.NewGuid():N}.wav");
            try
            {
                AquaSynthWavWriter.Write(wavPath, channels, 48000, AquaSynthWavFormat.Pcm16);
                Assert.True(File.Exists(wavPath));
                Assert.True(new FileInfo(wavPath).Length > 44);
            }
            finally
            {
                if (File.Exists(wavPath)) File.Delete(wavPath);
            }
        }
    }

    private static float Rms(float[] samples)
    {
        double sum = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            sum += (double)samples[i] * samples[i];
        }

        return (float)Math.Sqrt(sum / Math.Max(1, samples.Length));
    }

    private static bool IsToolchainMissing(string? error) =>
        error?.Contains("Faust toolchain not found", StringComparison.OrdinalIgnoreCase) == true ||
        error?.Contains("Faust DLL not found", StringComparison.OrdinalIgnoreCase) == true;

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AquaSynth.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("could not find repository root");
    }
}
