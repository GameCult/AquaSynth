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
    public void DslPolishHandlesSpacedLibEqualsMultilineTildeAtOutAfterOpgraphAndDuplicateTriggerLeaves()
    {
        const string script = """
            patch channels=1 duration=0.15
            lib sq = "stage_seq.lib"
            trigger /a/fire
            trigger /b/fire

            opgraph name=mod_voice freq=220 gain=0.1
            op name=op1 ratio=1 level=1
            out name=op1

            out =
                +( @/a/fire )
                ~ *(0.99)
                + (sq.exp_decay(0.02, @/b/fire) @
                4) * 0.25
            """;

        var patch = PatchScript.Parse(script);
        Assert.True(patch.HasOutput);
        Assert.Single(patch.OperatorGraphs);
        var triggers = patch.DspNodes.Where(n => n.Kind == PatchDspNodeKind.Trigger).ToList();
        Assert.Equal(2, triggers.Count);
        Assert.NotEqual(triggers[0].Name, triggers[1].Name);
        Assert.Equal("fire", triggers[0].Name);
        Assert.Equal("b_fire", triggers[1].Name);

        var export = FaustEmitter.Emit(patch, new FaustExportOptions("dsl_polish_test", SampleRate: 48000));
        Assert.Empty(export.Warnings);
        Assert.Contains("sq = library(\"stage_seq.lib\");", export.Source);
        Assert.Contains("fire = _aq_auto_trig(button(\"/a/fire\"));", export.Source);
        Assert.Contains("b_fire = _aq_auto_trig(button(\"/b/fire\"));", export.Source);

        var libDir = Path.Combine(RepositoryRoot(), "lib");
        using var compiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(
            SampleRate: 48000,
            MinRenderSeconds: 0.15f,
            LibrarySearchPaths: [libDir]));
        if (!compiler.TryCompileScript(new AquaSynthCompileIdentity("dsl_polish", "dsl_polish", script), out var compiled, out var error))
        {
            if (IsToolchainMissing(error)) return;
            Assert.Fail($"Native compile failed: {error}");
        }

        using (compiled)
        {
            Assert.Contains("a/fire", compiled!.ControlPaths);
            Assert.Contains("b/fire", compiled.ControlPaths);
            var samples = compiled.Render();
            Assert.NotEmpty(samples);
            Assert.All(samples, s => Assert.True(float.IsFinite(s)));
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
    [InlineData("patches/haven/actuator_ui.aqua", 1.65f)]
    [InlineData("patches/haven/autocannon.aqua", 2.29f)]
    [InlineData("patches/haven/erml_laser.aqua", 1.12f)]
    [InlineData("patches/haven/flamer_jet.aqua", 2.07f)]
    [InlineData("patches/haven/gauss_charge.aqua", 1.28f)]
    [InlineData("patches/haven/heavy_beam_laser.aqua", 1.80f)]
    [InlineData("patches/haven/heavy_gauss.aqua", 4.80f)]
    [InlineData("patches/haven/heavy_reload.aqua", 1.25f)]
    [InlineData("patches/haven/laser_ams.aqua", 0.88f)]
    [InlineData("patches/haven/laser_cockpit_int.aqua", 1.28f)]
    [InlineData("patches/haven/lbx_scatter.aqua", 2.35f)]
    [InlineData("patches/haven/machine_gun.aqua", 2.01f)]
    [InlineData("patches/haven/missile_launch.aqua", 2.40f)]
    [InlineData("patches/haven/missile_passby.aqua", 1.08f)]
    [InlineData("patches/haven/ppc_cannon.aqua", 3.28f)]
    [InlineData("patches/haven/ppc_charge.aqua", 2.27f)]
    [InlineData("patches/haven/pulse_laser.aqua", 1.50f)]
    [InlineData("patches/haven/rail_gauss.aqua", 2.95f)]
    [InlineData("patches/haven/rotary_cannon.aqua", 1.01f)]
    [InlineData("patches/haven/shell_casing.aqua", 1.20f)]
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

    [Fact]
    public void HavenEnergyLasersManifestCoversAll32CuesWithValidPatchesAndParameters()
    {
        VerifyHavenManifestAndSpotRender(
            "haven_energy_lasers.yaml",
            32,
            [
                "ER Small Laser.wav",
                "C_Heavy Small Laser.wav",
                "CLPL New1.wav",
                "Pulse Clan INT.wav",
                "Smalllaser_update.wav"
            ]);
    }

    [Fact]
    public void HavenPpcFlamerManifestCoversAll13CuesWithValidPatchesAndParameters()
    {
        VerifyHavenManifestAndSpotRender(
            "haven_ppc_flamer.yaml",
            13,
            [
                "CPPC_DEC2018_2.wav",
                "Snub_PPC2.wav",
                "ppc_internal4.wav",
                "PPC New CHarge.wav",
                "Flamer.wav",
                "FlamerStop.wav"
            ]);
    }

    [Fact]
    public void HavenGaussRailManifestCoversAll19CuesWithValidPatchesAndParameters()
    {
        VerifyHavenManifestAndSpotRender(
            "haven_gauss_rail.yaml",
            19,
            [
                "Gauss1.wav",
                "LightGauss.wav",
                "Gauss Sweet 1.wav",
                "Guass Charge_2019.wav",
                "Guass Hold_2019.wav",
                "Guass Discharge_2019.wav",
                "Gauss_HeavyCooldown.wav",
                "Guass_Heavy_Fire2_TP.wav"
            ]);
    }

    [Fact]
    public void HavenBallisticsManifestCoversAll50CuesWithValidPatchesAndParameters()
    {
        VerifyHavenManifestAndSpotRender(
            "haven_ballistics.yaml",
            50,
            [
                "AC20_2019_5.wav",
                "AC5.wav",
                "CUAC20_2.wav",
                "UAC5_new.wav",
                "LBX20.wav",
                "New LB10_4.wav",
                "RAC5.wav",
                "RAC_Spin2.wav",
                "ClanMG7.wav",
                "C_MG1 Muffle.wav",
                "CLan MG end.wav",
                "AMS3.wav"
            ]);

        var root = RepositoryRoot();
        string[] manifests =
        [
            "haven_energy_lasers.yaml",
            "haven_ppc_flamer.yaml",
            "haven_gauss_rail.yaml",
            "haven_ballistics.yaml"
        ];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in manifests)
        {
            foreach (var entry in ParseHavenManifest(Path.Combine(root, "patches", "haven", manifest)))
            {
                Assert.True(seen.Add(entry.Wav), $"Duplicate Haven cue across manifests: `{entry.Wav}` in `{manifest}`");
            }
        }

        Assert.Equal(114, seen.Count);
    }

    [Fact]
    public void HavenMissilesRocketsManifestCoversAll22CuesWithValidPatchesAndParameters()
    {
        VerifyHavenManifestAndSpotRender(
            "haven_missiles_rockets.yaml",
            22,
            [
                "ATM NEB1.wav",
                "ATMNEW_Sweet.wav",
                "IS LRM 1.wav",
                "MRM1.wav",
                "NEWSRM1.wav",
                "missilefire_internal2.wav",
                "missiles_2.wav",
                "SW01_Weapons_Explosive_ProtonTorpedoLauncher_Torpedo_Close_VAR_0.wav",
                "SW01_Weapons_Projectiles_GenericRocket_PassBy_VAR_01 2 0 0.wav",
                "SW01_Weapons_Projectiles_GenericRocket_TrailLoop_VAR_01 0 0 0.wav"
            ]);
    }

    [Fact]
    public void HavenReloadsActuatorsUiManifestCoversAll20CuesWithValidPatchesAndParameters()
    {
        VerifyHavenManifestAndSpotRender(
            "haven_reloads_actuators_ui.yaml",
            20,
            [
                "CannonReload2.wav",
                "eject.wav",
                "lrm_srm_reload.wav",
                "reload.wav",
                "SC1.wav",
                "SC5.wav",
                "SC9.wav",
                "turret9.wav",
                "Utilities-Mine or System activation-05.wav",
                "Utilities-Mine or System activation-07.wav"
            ]);
    }

    [Fact]
    public void HavenAllSixManifestsCover156UniqueCuesWithZeroOverlap()
    {
        var root = RepositoryRoot();
        (string FileName, int ExpectedCount)[] manifests =
        [
            ("haven_energy_lasers.yaml", 32),
            ("haven_ppc_flamer.yaml", 13),
            ("haven_gauss_rail.yaml", 19),
            ("haven_ballistics.yaml", 50),
            ("haven_missiles_rockets.yaml", 22),
            ("haven_reloads_actuators_ui.yaml", 20)
        ];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        foreach (var (manifest, expectedCount) in manifests)
        {
            var entries = ParseHavenManifest(Path.Combine(root, "patches", "haven", manifest));
            Assert.Equal(expectedCount, entries.Count);
            total += entries.Count;
            foreach (var entry in entries)
            {
                Assert.True(seen.Add(entry.Wav), $"Duplicate Haven cue across manifests: `{entry.Wav}` in `{manifest}`");
            }
        }

        Assert.Equal(156, total);
        Assert.Equal(156, seen.Count);
    }

    private static void VerifyHavenManifestAndSpotRender(string manifestFileName, int expectedCount, string[] spotCues)
    {
        var root = RepositoryRoot();
        var manifestPath = Path.Combine(root, "patches", "haven", manifestFileName);
        Assert.True(File.Exists(manifestPath), $"Missing manifest: {manifestPath}");

        var entries = ParseHavenManifest(manifestPath);
        Assert.Equal(expectedCount, entries.Count);
        Assert.Equal(expectedCount, entries.Select(e => e.Wav).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var parsedPatches = new Dictionary<string, SynthPatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var patchFullPath = Path.Combine(root, entry.Patch.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(patchFullPath), $"Missing patch `{entry.Patch}` for `{entry.Wav}`");

            if (!parsedPatches.TryGetValue(entry.Patch, out var parsed))
            {
                parsed = PatchScript.Parse(File.ReadAllText(patchFullPath));
                parsedPatches[entry.Patch] = parsed;
            }

            var paramByPath = parsed.Parameters.ToDictionary(p => p.Path, StringComparer.OrdinalIgnoreCase);
            Assert.NotEmpty(entry.Params);
            foreach (var (paramPath, value) in entry.Params)
            {
                Assert.True(paramByPath.TryGetValue(paramPath, out var paramDef),
                    $"Cue `{entry.Wav}` references unknown param `{paramPath}` in `{entry.Patch}`.");
                Assert.InRange(value, paramDef!.Min, paramDef.Max);
            }
        }

        // Spot-render representative parameterized presets natively to verify bounded stereo output.
        // Cache compiled Faust instances per .aqua path so multi-cue presets share one LLVM compile.
        var libDir = Path.Combine(root, "lib");
        using var compiler = new AquaSynthPatchCompiler(new AquaSynthNativeOptions(
            SampleRate: 48000,
            MaxRenderSeconds: 7.0f,
            LibrarySearchPaths: [libDir]));

        var spotEntries = spotCues.Select(cue => entries.Single(e => e.Wav == cue)).ToList();
        var maxDurationByPatch = spotEntries
            .GroupBy(e => e.Patch, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(e => e.DurationSeconds), StringComparer.OrdinalIgnoreCase);

        var compiledPatches = new Dictionary<string, AquaSynthCompiledPatch>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var entry in spotEntries)
            {
                if (!compiledPatches.TryGetValue(entry.Patch, out var compiled))
                {
                    var patchFullPath = Path.Combine(root, entry.Patch.Replace('/', Path.DirectorySeparatorChar));
                    var script = File.ReadAllText(patchFullPath);
                    var export = FaustEmitter.Emit(parsedPatches[entry.Patch], new FaustExportOptions(
                        AquaSynthNativeCompiler.SafeFaustName(Path.GetFileNameWithoutExtension(entry.Patch)),
                        SampleRate: 48000));

                    if (!compiler.TryCompileSource(
                        new AquaSynthCompileIdentity(entry.Patch, entry.Patch, script),
                        export.Source,
                        maxDurationByPatch[entry.Patch],
                        out compiled,
                        out var error))
                    {
                        if (IsToolchainMissing(error)) return;
                        Assert.Fail($"Native compile failed for preset `{entry.Wav}` ({entry.Patch}): {error}");
                    }

                    compiledPatches[entry.Patch] = compiled!;
                }

                var channels = compiled!.RenderChannels(entry.Params);
                Assert.Equal(2, channels.Length);
                var frameCount = Math.Min(channels[0].Length, (int)MathF.Ceiling(entry.DurationSeconds * 48000));
                var peak = 0f;
                var maxDiff = 0f;
                for (var i = 0; i < frameCount; i++)
                {
                    Assert.True(float.IsFinite(channels[0][i]) && float.IsFinite(channels[1][i]));
                    peak = MathF.Max(peak, MathF.Max(MathF.Abs(channels[0][i]), MathF.Abs(channels[1][i])));
                    maxDiff = MathF.Max(maxDiff, MathF.Abs(channels[0][i] - channels[1][i]));
                }

                Assert.InRange(peak, 0.15f, 0.99f);
                Assert.True(maxDiff > 0.01f, $"Expected stereo spread for `{entry.Wav}`, got maxDiff={maxDiff}");
            }
        }
        finally
        {
            foreach (var compiled in compiledPatches.Values)
            {
                compiled.Dispose();
            }
        }
    }

    private sealed record HavenManifestEntry(string Wav, string Patch, float DurationSeconds, Dictionary<string, float> Params);

    private static List<HavenManifestEntry> ParseHavenManifest(string path)
    {
        var entries = new List<HavenManifestEntry>();
        string? wav = null;
        string? patch = null;
        var duration = 1.0f;
        Dictionary<string, float>? currentParams = null;
        var inParams = false;

        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.TrimEnd();
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            if (trimmed.StartsWith("- wav:", StringComparison.Ordinal))
            {
                if (wav is not null && patch is not null && currentParams is not null)
                {
                    entries.Add(new HavenManifestEntry(wav, patch, duration, currentParams));
                }

                wav = trimmed["- wav:".Length..].Trim().Trim('"');
                patch = null;
                duration = 1.0f;
                currentParams = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                inParams = false;
            }
            else if (wav is not null && trimmed.StartsWith("patch:", StringComparison.Ordinal))
            {
                patch = trimmed["patch:".Length..].Trim().Trim('"');
                inParams = false;
            }
            else if (wav is not null && trimmed.StartsWith("duration_s:", StringComparison.Ordinal))
            {
                duration = float.Parse(trimmed["duration_s:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                inParams = false;
            }
            else if (wav is not null && trimmed == "params:")
            {
                inParams = true;
            }
            else if (inParams && currentParams is not null && trimmed.StartsWith('/'))
            {
                var colon = trimmed.IndexOf(':');
                Assert.True(colon > 0, $"Invalid param line `{trimmed}` for `{wav}`");
                var key = trimmed[..colon].Trim();
                var val = float.Parse(trimmed[(colon + 1)..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                currentParams[key] = val;
            }
        }

        if (wav is not null && patch is not null && currentParams is not null)
        {
            entries.Add(new HavenManifestEntry(wav, patch, duration, currentParams));
        }

        return entries;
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
