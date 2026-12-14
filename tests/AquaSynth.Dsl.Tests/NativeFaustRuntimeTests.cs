using AquaSynth.Dsl;
using AquaSynth.Faust;

namespace AquaSynth.Dsl.Tests;

[Collection("NativeFaust")]
public sealed class NativeFaustRuntimeTests
{
    [Fact]
    public void CompileKeyTracksRevisionNameAndScript()
    {
        var first = new AquaSynthCompileIdentity("patch", "tone", "voice wave=sine freq=440 gain=.1", 1);
        var same = new AquaSynthCompileIdentity("patch", "tone", "voice wave=sine freq=440 gain=.1", 1);
        var changed = new AquaSynthCompileIdentity("patch", "tone", "voice wave=sine freq=441 gain=.1", 1);

        Assert.Equal(first.CompileKey, same.CompileKey);
        Assert.NotEqual(first.CompileKey, changed.CompileKey);
    }

    [Fact]
    public void NativeFaustPatchCompilerRendersAudiblePatchWhenToolchainIsAvailable()
    {
        const string script = """
            voice
                wave=sine
                freq=440
                gain=0.2
                attack=0.001
                sustain=0.06
                decay=0.12
            """;

        using var compiler = new AquaSynthPatchCompiler();
        if (!compiler.TryCompileScript(new AquaSynthCompileIdentity("native_smoke", "native_smoke", script), out var patch, out var error))
        {
            if (error?.Contains("Faust toolchain not found", StringComparison.OrdinalIgnoreCase) == true ||
                error?.Contains("Faust DLL not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return;
            }

            Assert.Fail($"AquaSynth native Faust render failed: {error}");
        }

        using (patch)
        {
            var samples = patch!.Render(1.0f);
            Assert.True(samples.Length > 2048, $"Rendered too few samples: {samples.Length}.");
            Assert.Contains(samples, sample => MathF.Abs(sample) > 0.001f);
            Assert.InRange(samples.Max(sample => MathF.Abs(sample)), 0.001f, 1.0f);
        }
    }

    [Fact]
    public void NativeFaustStreamingPatchProcessesInputBlocksWhenToolchainIsAvailable()
    {
        const string source = """
            import("stdfaust.lib");
            gain = hslider("gain", 1.0, 0.0, 2.0, 0.001);
            process = _ * gain;
            """;

        using var compiler = new AquaSynthPatchCompiler();
        if (!compiler.TryCompileSource(
            new AquaSynthCompileIdentity("native_streaming_smoke", "native_streaming_smoke", source),
            source,
            0.05f,
            out var patch,
            out var error))
        {
            if (error?.Contains("Faust toolchain not found", StringComparison.OrdinalIgnoreCase) == true ||
                error?.Contains("Faust DLL not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return;
            }

            Assert.Fail($"AquaSynth native Faust streaming compile failed: {error}");
        }

        using (patch)
        using (var stream = patch!.CreateStreamingPatch())
        {
            Assert.Equal(1, stream.InputCount);
            Assert.Equal(1, stream.OutputCount);

            var input = new[] { Enumerable.Repeat(0.25f, 128).ToArray() };
            var output = new[] { new float[128] };
            stream.ProcessBlock(input, output, 128, new Dictionary<string, float>
            {
                ["gain"] = 0.5f
            });

            Assert.All(output[0], sample => Assert.InRange(sample, 0.124f, 0.126f));
        }
    }

    [Fact]
    public void NativeFaustStreamingPatchReadsDebugProbeBargraphsWhenToolchainIsAvailable()
    {
        const string source = """
            import("stdfaust.lib");
            tone = os.osc(440);
            process = attach(tone * 0.1, abs(tone) : vbargraph("/debug/level", 0.0, 1.0));
            """;

        using var compiler = new AquaSynthPatchCompiler();
        if (!compiler.TryCompileSource(
            new AquaSynthCompileIdentity("native_probe_smoke", "native_probe_smoke", source),
            source,
            0.05f,
            out var patch,
            out var error))
        {
            if (error?.Contains("Faust toolchain not found", StringComparison.OrdinalIgnoreCase) == true ||
                error?.Contains("Faust DLL not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return;
            }

            Assert.Fail($"AquaSynth native Faust probe compile failed: {error}");
        }

        using (patch)
        using (var stream = patch!.CreateStreamingPatch())
        {
            Assert.Contains("debug/level", patch.ProbePaths);
            Assert.Contains("debug/level", stream.ProbePaths);

            var output = new[] { new float[256] };
            stream.ProcessBlock([], output, 256);

            var level = stream.ReadProbe("/debug/level");
            Assert.InRange(level, 0.0f, 1.0f);
            Assert.Contains(stream.SnapshotProbes(), pair => pair.Key == "debug/level" && pair.Value >= 0.0f);
        }
    }

    [Fact]
    public void NativeFaustCompiledPatchExposesPrimitiveControlSurfaceCatalogWhenToolchainIsAvailable()
    {
        const string script = """
            morphology name=oral length_cm=17 diameters=.6,.8,1.2,1.5,.9
            waveguide_path name=oral_path morphology=oral loss=.998
            source_port name=folds path=oral_path pressure=.7 tension=.55 opening=.45 noise=.05 impedance=.3
            radiation_load name=mouth path=oral_path aperture=.8 reflection=-.82 impedance=.28
            vocal_network name=voice paths=oral_path sources=folds radiation=mouth
            vocal network=voice freq=150 gain=.2 sustain=.05 decay=.04
            """;

        using var compiler = new AquaSynthPatchCompiler();
        if (!compiler.TryCompileScript(new AquaSynthCompileIdentity("native_surface_smoke", "native_surface_smoke", script), out var patch, out var error))
        {
            if (error?.Contains("Faust toolchain not found", StringComparison.OrdinalIgnoreCase) == true ||
                error?.Contains("Faust DLL not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return;
            }

            Assert.Fail($"AquaSynth native Faust surface compile failed: {error}");
        }

        using (patch)
        {
            Assert.Contains("/vocal/sources/0/pressure", patch!.ControlSurfaces.SurfacePaths);
            Assert.Contains("vocal/sources/0/pressure", patch.ControlPaths);

            var timeline = patch.ControlSurfaces.CreateTimeline(includePatchSplines: false);
            timeline.SetFuturePoint("/vocal/sources/0/pressure", timeSeconds: .01f, normalizedValue: .9f, nowSeconds: 0);
            var controls = patch.ControlValuesAt(timeline, .01f);
            var samples = patch.Render(controls);

            Assert.Contains("/vocal/sources/0/pressure", controls.Keys);
            Assert.Contains("/vocal/radiation/0/reflection", controls.Keys);
            Assert.True(samples.Length > 1024);
            Assert.Contains(samples, sample => MathF.Abs(sample) > 0.0001f);
        }
    }

    // Two back-to-back gestures on one surface. The engine's ControlSplineTimeline merges them into one absolute curve, so
    // after the loud gesture ends the quiet one owns the value; summing per-spline offsets would keep the loud tail on top.
    private const string BackToBackPressure = """
        morphology name=oral length_cm=17 diameters=.6,.8,1.2,1.5,.9
        waveguide_path name=oral_path morphology=oral loss=.998
        source_port name=folds path=oral_path pressure=.5 tension=.55 opening=.45 noise=0 impedance=.3
        radiation_load name=mouth path=oral_path aperture=.8 reflection=-.82 impedance=.28
        vocal_network name=voice paths=oral_path sources=folds radiation=mouth
        {0}
        vocal network=voice freq=150 gain=.2 sustain=.5
        """;

    private const string LoudGesture = "control_spline name=loud surface=/vocal/sources/0/pressure points=0:1,0.1:1";
    private const string QuietGesture = "control_spline name=quiet surface=/vocal/sources/0/pressure points=0.2:.05,0.5:.05";

    [Fact]
    public void ExporterEmitsOneMergedSplinePerSurfaceWithTimelineSemantics()
    {
        var both = PatchScript.Parse(string.Format(BackToBackPressure, LoudGesture + "\n" + QuietGesture));
        var source = FaustEmitter.Emit(both, new FaustExportOptions("merged")).Source;
        var surface = both.ControlSurfaces.Single(candidate => candidate.Path == "/vocal/sources/0/pressure");

        var timeline = new ControlSplineTimeline(both.ControlSplines);
        Assert.InRange(timeline.ValueAt(surface.Path, .35f), .04f, .06f);

        // the surface carries one spline over the union of both gestures' points, not one spline per gesture
        Assert.Contains("/splines/loud_quiet/0/value", source);
        Assert.Contains("/splines/loud_quiet/3/value", source);
        Assert.DoesNotContain("/splines/loud/", source);
        Assert.DoesNotContain("/splines/quiet/", source);

        // single-spline surfaces keep their own spline
        var single = FaustEmitter.Emit(PatchScript.Parse(string.Format(BackToBackPressure, QuietGesture)), new FaustExportOptions("single")).Source;
        Assert.Contains("/splines/quiet/0/value", single);
    }

    [Fact]
    public void MergedSurfaceSplinesRenderTheQuietGestureAfterTheLoudOneEnds()
    {
        var both = RenderTailRms(string.Format(BackToBackPressure, LoudGesture + "\n" + QuietGesture));
        var quietOnly = RenderTailRms(string.Format(BackToBackPressure, QuietGesture));
        if (both is null || quietOnly is null) return;

        Assert.True(quietOnly > 0, "reference render is silent");
        Assert.InRange(both.Value / quietOnly.Value, .8, 1.25);
    }

    [Fact]
    public void StreamingPatchResetReTriggersPooledAquaVoiceDeterministically()
    {
        const string script = """
            voice
                wave=sine
                freq=440
                gain=0.25
                attack=0.001
                sustain=0.02
                decay=0.04
            """;

        using var compiler = new AquaSynthPatchCompiler();
        if (!compiler.TryCompileScript(new AquaSynthCompileIdentity("pooled_reset_smoke", "pooled_reset_smoke", script), out var patch, out var error))
        {
            if (error?.Contains("Faust toolchain not found", StringComparison.OrdinalIgnoreCase) == true ||
                error?.Contains("Faust DLL not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return;
            }

            Assert.Fail($"AquaSynth native Faust pooled reset compile failed: {error}");
        }

        using (patch)
        using (var stream = patch!.CreateStreamingPatch())
        {
            var channels = Math.Max(1, stream.OutputCount);
            var firstTrigger = CreateChannelBuffers(channels, 256);
            stream.ProcessBlock([], firstTrigger, 256);
            var initialPeak = firstTrigger[0].Max(MathF.Abs);
            Assert.True(initialPeak > 0.05f, $"Expected audible initial trigger peak, got {initialPeak}.");

            // Advance past attack + sustain + decay into near-silence.
            var drain = CreateChannelBuffers(channels, 4096);
            stream.ProcessBlock([], drain, 4096);
            var tailPeak = drain[0][^256..].Max(MathF.Abs);
            Assert.True(tailPeak < initialPeak * 0.2f, $"Expected decayed tail before reset (tail={tailPeak}, initial={initialPeak}).");

            // Zero-alloc Reset() re-initializes the DSP instance to the exact initial trigger state.
            stream.Reset();
            var reTriggered = CreateChannelBuffers(channels, 256);
            stream.ProcessBlock([], reTriggered, 256);

            Assert.Equal(firstTrigger[0], reTriggered[0]);
        }
    }

    [Fact]
    public void StreamingPatchTryGetControlZoneAndSetControlDirectModulatesThrusterDsp()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var thrusterPath = Path.Combine(repoRoot, "patches", "thruster", "thruster.dsp");
        Assert.True(File.Exists(thrusterPath), $"Expected thruster.dsp at {thrusterPath}.");
        var source = File.ReadAllText(thrusterPath);

        using var compiler = new AquaSynthPatchCompiler();
        if (!compiler.TryCompileSource(
            new AquaSynthCompileIdentity("thruster_direct_control", "thruster_direct_control", source),
            source,
            0.5f,
            out var patch,
            out var error))
        {
            if (error?.Contains("Faust toolchain not found", StringComparison.OrdinalIgnoreCase) == true ||
                error?.Contains("Faust DLL not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return;
            }

            Assert.Fail($"AquaSynth native Faust thruster compile failed: {error}");
        }

        using (patch)
        using (var stream = patch!.CreateStreamingPatch())
        {
            Assert.False(stream.TryGetControlZone("/nonexistent_control", out var missingZone));
            Assert.Equal(IntPtr.Zero, missingZone);

            Assert.True(stream.TryGetControlZone("/rpm", out var slashZone));
            Assert.True(stream.TryGetControlZone("rpm", out var bareZone));
            Assert.NotEqual(IntPtr.Zero, slashZone);
            Assert.Equal(slashZone, bareZone);

            var channels = Math.Max(1, stream.OutputCount);
            var block = CreateChannelBuffers(channels, 2048);

            // Settle at idle RPM (350) via direct zero-alloc zone write.
            stream.SetControlDirect(slashZone, 350f);
            for (var i = 0; i < 12; i++)
            {
                stream.ProcessBlock([], block, 2048);
            }

            Assert.All(block[0], sample => Assert.True(float.IsFinite(sample)));
            var idleRms = MathF.Sqrt(block[0].Sum(s => s * s) / block[0].Length);

            // Sweep to high RPM (5600) via direct zero-alloc zone write.
            stream.SetControlDirect(slashZone, 5600f);
            for (var i = 0; i < 12; i++)
            {
                stream.ProcessBlock([], block, 2048);
            }

            Assert.All(block[0], sample => Assert.True(float.IsFinite(sample)));
            var highRms = MathF.Sqrt(block[0].Sum(s => s * s) / block[0].Length);

            Assert.True(idleRms > 0.001f, $"Expected non-silent idle thruster RMS, got {idleRms}.");
            Assert.True(highRms > idleRms * 1.4f, $"Expected high-RPM thruster RMS ({highRms}) to exceed idle RMS ({idleRms}) by >1.4x.");
        }
    }

    private static float[][] CreateChannelBuffers(int channels, int frameCount)
    {
        var buffers = new float[channels][];
        for (var i = 0; i < channels; i++)
        {
            buffers[i] = new float[frameCount];
        }

        return buffers;
    }

    private static double? RenderTailRms(string script)
    {
        using var compiler = new AquaSynthPatchCompiler();
        var source = FaustEmitter.Emit(PatchScript.Parse(script), new FaustExportOptions("merge_probe")).Source;
        if (!compiler.TryCompileSource(new AquaSynthCompileIdentity("merge_probe", "merge_probe", script), source, .6f, out var patch, out var error))
        {
            if (error?.Contains("Faust toolchain not found", StringComparison.OrdinalIgnoreCase) == true ||
                error?.Contains("Faust DLL not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return null;
            }

            Assert.Fail($"merge probe compile failed: {error}");
        }

        using (patch)
        {
            var samples = patch!.Render(1.0f);
            var rate = 48000;
            var window = samples.Skip((int)(.35 * rate)).Take((int)(.1 * rate)).ToArray();
            Assert.True(window.Length > 1000, $"render too short: {samples.Length}");
            return Math.Sqrt(window.Sum(sample => (double)sample * sample) / window.Length);
        }
    }
}
