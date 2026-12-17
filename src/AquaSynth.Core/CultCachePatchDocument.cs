using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;

namespace AquaSynth.Dsl;

[CultDocument("aquasynth.sound_claims", "aquasynth.sound_claims.v1")]
[CultGlobal]
[MessagePackObject]
public sealed record CultCachePatchDocument(
    [property: Key(0)] string Type,
    [property: Key(1)] string Schema,
    [property: Key(2)] int Version,
    [property: Key(3)] string[] GeneratedFrom,
    [property: Key(4)] CultCachePatchDatabase PatchDatabase,
    [property: Key(5)] CultCachePatchClaimCard[] PatchClaims,
    [property: Key(6)] CultCacheSpeechClaimCard[] SpeechClaims);

[MessagePackObject]
public sealed record CultCachePatchDatabase(
    [property: Key(0)] string SourcePath,
    [property: Key(1)] CultCachePatchDatabaseEntry[] Entries);

[MessagePackObject]
public sealed record CultCachePatchDatabaseEntry(
    [property: Key(0)] string Path,
    [property: Key(1)] string Family,
    [property: Key(2)] string Name,
    [property: Key(3)] string Source,
    [property: Key(4)] string Notes,
    [property: Key(5), CultElementId("Path")] string ElementId = "");

[MessagePackObject]
public sealed record CultCachePatchClaimCard(
    [property: Key(0)] string Id,
    [property: Key(1)] string? PatchPath,
    [property: Key(2)] CultCacheReferenceTruth Reference,
    [property: Key(3)] CultCacheIntentTruth Intent,
    [property: Key(4)] string Tier,
    [property: Key(5)] CultCacheProofTruth Proof,
    [property: Key(6), CultElementId("Id")] string ElementId = "");

[MessagePackObject]
public sealed record CultCacheSpeechClaimCard(
    [property: Key(0)] string Id,
    [property: Key(1)] CultCacheUtteranceSourceTruth UtteranceSource,
    [property: Key(2)] CultCacheSpeechTargetTruth Target,
    [property: Key(3)] CultCacheIntentTruth Intent,
    [property: Key(4)] string Tier,
    [property: Key(5)] CultCacheProofTruth Proof,
    [property: Key(6), CultElementId("Id")] string ElementId = "");

[MessagePackObject]
public sealed record CultCacheReferenceTruth(
    [property: Key(0)] string SynthOrSource,
    [property: Key(1)] string FixtureOrArtifact,
    [property: Key(2)] string LicenseScope);

[MessagePackObject]
public sealed record CultCacheUtteranceSourceTruth(
    [property: Key(0)] string TextOrIpa,
    [property: Key(1)] string PhonemeSource,
    [property: Key(2)] string ReferenceRenderer);

[MessagePackObject]
public sealed record CultCacheSpeechTargetTruth(
    [property: Key(0)] string AnatomyOrProfile,
    [property: Key(1)] string[] PhoneticConstraints);

[MessagePackObject]
public sealed record CultCacheIntentTruth(
    [property: Key(0)] string PerceptualClaim,
    [property: Key(1)] string UseContext);

[MessagePackObject]
public sealed record CultCacheProofTruth(
    [property: Key(0)] string LatestRenderArtifact,
    [property: Key(1)] CultCacheListeningReceipt LatestListeningReceipt,
    [property: Key(2)] string MetricSummary,
    [property: Key(3)] string[] KnownLies);

[MessagePackObject]
public sealed record CultCacheListeningReceipt(
    [property: Key(0)] string Subject,
    [property: Key(1)] string TouchedSurface,
    [property: Key(2)] string RemainingContamination,
    [property: Key(3)] string WitnessSentence);

public static class CultCachePatchDocumentStore
{
    public static async Task WriteDefaultAsync(string filePath)
    {
        // Opening hydrates; this file holds exactly the default document, so everything else goes before the write.
        using var cache = CultCacheMessagePack.Create(filePath);
        foreach (var stale in cache.AllStoredDocuments.Where(stored => stored.Key.Value != CultCachePatchDocumentCatalog.Key).ToArray())
        {
            cache.Remove(stale.Key);
        }

        await cache.UpsertAsync(
            CultCachePatchDocumentCatalog.CreateDefault(),
            new CultRecordHandle<CultCachePatchDocument>(new CultRecordKey(CultCachePatchDocumentCatalog.Key)))
            .ConfigureAwait(false);
        await cache.FlushAsync().ConfigureAwait(false);
    }

    public static async Task<CultCachePatchDocument> ReadAsync(string filePath)
    {
        using var cache = await CultCacheMessagePack.OpenAsync(filePath).ConfigureAwait(false);
        if (!cache.TryGet(new CultRecordKey(CultCachePatchDocumentCatalog.Key), out CultCachePatchDocument? document))
        {
            throw new InvalidOperationException($"CultCache document '{CultCachePatchDocumentCatalog.Key}' was not found in {filePath}.");
        }

        return document ?? throw new InvalidOperationException($"CultCache document '{CultCachePatchDocumentCatalog.Key}' resolved as null.");
    }
}

public static class CultCachePatchDocumentCatalog
{
    public const string Type = "cultcache.document.aquasynth.sound_claims";
    public const string Schema = "cultcache/aquasynth/sound-claims.v1";
    public const string Key = "aquasynth:sound-claims";

    public static CultCachePatchDocument CreateDefault() =>
        new(
            Type,
            Schema,
            1,
            [
                "patches/library.yaml",
                "src/AquaSynth.Core/ReferenceRebuilds.cs",
                "docs/ipa-vocal-tract-roadmap.md",
                "state/scratch.md"
            ],
            new CultCachePatchDatabase("patches/library.yaml", [.. PatchEntries]),
            [.. PatchClaims],
            [.. SpeechClaims]);

    public static readonly IReadOnlyList<CultCachePatchDatabaseEntry> PatchEntries =
    [
        new("patches/808/clap.aqua", "808", "clap", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/808/cowbell.aqua", "808", "cowbell", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/808/hat.aqua", "808", "hat", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/808/kick.aqua", "808", "kick", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/808/snare.aqua", "808", "snare", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/808/tom.aqua", "808", "tom", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/advanced/additive-pad.aqua", "advanced", "additive-pad", "BuiltInScripts.ReferenceScripts", "Additive body plus PAD spectral halo; slow controls own bloom and air."),
        new("patches/advanced/aurora-pad.aqua", "advanced", "aurora-pad", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/advanced/bird-syrinx.aqua", "advanced", "bird-syrinx", "Graph-native syrinx patch", "Paired labial source-port bird voice for differentiable training and audition."),
        new("patches/advanced/electro-drop-demo.aqua", "advanced", "electro-drop-demo", "AquaSynth song-swarm synthesis demo", "Electro/complextro demo with intro/build/drop section gates, layered bass chops, additive wash, shaped texture, and mix automation."),
        new("patches/advanced/glass-creature.aqua", "advanced", "glass-creature", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/advanced/machine-breath.aqua", "advanced", "machine-breath", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/advanced/ritual-sequence.aqua", "advanced", "ritual-sequence", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/advanced/subtractive-drums.aqua", "advanced", "subtractive-drums", "BuiltInScripts.ReferenceScripts", "Filtered subtractive drum voices with pitched bodies, noise skins, and bright metal."),
        new("patches/advanced/syrinx-voice.aqua", "advanced", "syrinx-voice", "BuiltInScripts.ReferenceScripts", "Graph-native paired-labium voice with modulated pressure, opening, and beak radiation."),
        new("patches/bfxr/coin-spark.aqua", "bfxr", "coin-spark", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/bfxr/portal-chirp.aqua", "bfxr", "portal-chirp", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/bfxr/shield-pop.aqua", "bfxr", "shield-pop", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/bfxr/ui-bloom.aqua", "bfxr", "ui-bloom", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/dx7/algorithm-32-additive-organ.aqua", "dx7", "Algorithm 32 additive organ", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/dx7/algorithm-8-bright-pair.aqua", "dx7", "Algorithm 8 bright pair", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/dx7/public-domain-mc-mm-5-3.aqua", "dx7", "Public-domain MC-MM 5-3", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/dx7/public-domain/prc-synth1-calibrated.aqua", "dx7/public-domain", "PRC SYNTH1 calibrated", "analog1.syx voice 17 parity probe", "Generated from latest calibrated DX7 lowering."),
        new("patches/examples/language-tour.aqua", "examples", "Language Tour", "BuiltInScripts.PatchScriptExample", "Parser and DSL feature tour."),
        new("patches/fm-bell/bell.aqua", "fm-bell", "bell", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/fm-bell/chime.aqua", "fm-bell", "chime", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/fm-bell/coin.aqua", "fm-bell", "coin", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/fm-bell/gong.aqua", "fm-bell", "gong", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/sfxr/blip.aqua", "sfxr", "blip", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/sfxr/classic/classic-sfxr-abstract-golf.aqua", "sfxr/classic", "Classic SFXR Abstract Golf", "BuiltInScripts.ClassicSfxrAbstractGolfScript", "Compressed SFXR-derived multi-sound golf fixture."),
        new("patches/sfxr/explosion.aqua", "sfxr", "explosion", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/sfxr/hit.aqua", "sfxr", "hit", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/sfxr/jump.aqua", "sfxr", "jump", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/sfxr/laser.aqua", "sfxr", "laser", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/sfxr/pickup.aqua", "sfxr", "pickup", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/sfxr/powerup.aqua", "sfxr", "powerup", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/wobble-bass/growl.aqua", "wobble-bass", "growl", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/wobble-bass/neuro.aqua", "wobble-bass", "neuro", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/wobble-bass/talker.aqua", "wobble-bass", "talker", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/wobble-bass/yoy.aqua", "wobble-bass", "yoy", "BuiltInScripts.ReferenceScripts", "Stock reference patch exported from the in-code catalog."),
        new("patches/haven/actuator_ui.aqua", "haven", "actuator_ui", "Haven mechanical SFX reference port", "Parameterized stereo turret servo actuator & cockpit mine/system activation sequence with steady gear-whine motor, hydraulic latches, relay clicks, and dual confirmation chirps."),
        new("patches/haven/autocannon.aqua", "haven", "autocannon", "Haven mechanical SFX reference port", "Parameterized stereo Autocannon (AC2/5/8/10/20, UAC double-tap, BigCannon) with propellant muzzle-brake blast, supersonic N-wave crack, gunsteel breech recoil clank, and canyon tail."),
        new("patches/haven/erml_laser.aqua", "haven", "erml_laser", "Haven mechanical SFX reference port", "Parameterized stereo continuous beam laser (Small/Medium/Large/ER/Clan) with allpass dispersive ignition, arc wavetable non-integer FM core, chassis FIR, plasma roar/sizzle, and thermal vent sigh."),
        new("patches/haven/flamer_jet.aqua", "haven", "flamer_jet", "Haven mechanical SFX reference port", "Stereo pressurized flamer jet & shutoff cue with piezo spark, fluttering turbulent combustion roar, nozzle hiss, and fuel-valve cutoff clack."),
        new("patches/haven/gauss_charge.aqua", "haven", "gauss_charge", "Haven mechanical SFX reference port", "Parameterized stereo Gauss capacitor charge, magnetic hold, discharge, and heavy cooldown driven by rail wavetable non-integer FM, ring-mod EM tearing, rail modal hull ring, and chassis FIR."),
        new("patches/haven/heavy_beam_laser.aqua", "haven", "heavy_beam_laser", "Haven mechanical SFX reference port", "Stereo Clan Heavy Beam Laser with wavefolded arc/rail wavetable overload, dispersive ignition, chassis FIR, harsh arc crackle, gunsteel housing, and thermal vent sigh."),
        new("patches/haven/heavy_gauss.aqua", "haven", "heavy_gauss", "Haven mechanical SFX reference port", "Stereo Heavy Gauss Rifle with rail wavetable coil charge, compressed gunshot crack, dual cannon blast, pm.modeFilter rail ring, barrel FIR, and canyon tail."),
        new("patches/haven/heavy_reload.aqua", "haven", "heavy_reload", "Haven mechanical SFX reference port", "Parameterized stereo 3-stage Mech Reload & Eject (CannonReload2/eject/lrm_srm_reload/reload*) with staged receiver/bolt modal housings, pneumatic clicks, and rack slide."),
        new("patches/haven/laser_ams.aqua", "haven", "laser_ams", "Haven mechanical SFX reference port", "Stereo Laser AMS with rapid high-pitch point-defense pulse train, bright ionized spark sear, and turret servo click."),
        new("patches/haven/laser_cockpit_int.aqua", "haven", "laser_cockpit_int", "Haven mechanical SFX reference port", "Stereo muffled cockpit interior laser & interior pulse with bulkhead low-pass, hull modal resonance, and capacitor thump."),
        new("patches/haven/lbx_scatter.aqua", "haven", "lbx_scatter", "Haven mechanical SFX reference port", "Parameterized stereo LBX Cluster/Flak Autocannon (LBX5/10/20) with staggered multi-pellet scatter-crack, heavy shotgun propellant concussion, shrapnel wash, breech recoil, and wide canyon tail."),
        new("patches/haven/machine_gun.aqua", "haven", "machine_gun", "Haven mechanical SFX reference port", "Parameterized stereo Machine Gun & Ballistic AMS (LMG/MG/HMG, cockpit muffle, end/tail cues, point-defense AMS) with cyclic muzzle punch, bolt snap chatter, optional Gatling whir, and receiver stop clack."),
        new("patches/haven/missile_launch.aqua", "haven", "missile_launch", "Haven mechanical SFX reference port", "Parameterized stereo Missile, Salvo & Torpedo Launcher (LRM/MRM/SRM/ATM/Torpedo/TrailLoop) with staggered tube pneumatic pops, solid-fuel rocket plume roar, optional torpedo sweep, and canyon tail."),
        new("patches/haven/missile_passby.aqua", "haven", "missile_passby", "Haven mechanical SFX reference port", "Parameterized stereo Rocket & Missile Doppler Passby with inverse-square approach swell, downward Doppler pitch shift, supersonic air-tear, and stereo L/R pan sweep."),
        new("patches/haven/ppc_cannon.aqua", "haven", "ppc_cannon", "Haven mechanical SFX reference port", "Parameterized stereo Particle Projector Cannon (Light/IS/Clan/Heavy/Snub/Cockpit) with dispersive arc crack, ring-mod plasma tear, compressed sub boom, pm.modeFilter barrel ring, barrel FIR, and canyon tail."),
        new("patches/haven/ppc_charge.aqua", "haven", "ppc_charge", "Haven mechanical SFX reference port", "Stereo PPC capacitor charge & recharge cycle with rising transformer surge, pulsing corona crackle, and relay lock clicks."),
        new("patches/haven/pulse_laser.aqua", "haven", "pulse_laser", "Haven mechanical SFX reference port", "Stereo Pulse Laser with rhythmic gated chop train, per-pulse arc wavetable non-integer FM core, chassis FIR, titanium housing, and thermal vent sigh."),
        new("patches/haven/rail_gauss.aqua", "haven", "rail_gauss", "Haven mechanical SFX reference port", "Parameterized stereo Gauss / Magnetic Railgun (Light/Standard/Sweetener) with rail wavetable coil charge, compressed gunshot & supersonic crack, cannon blast, pm.modeFilter rail ring, barrel FIR, and canyon tail."),
        new("patches/haven/rotary_cannon.aqua", "haven", "rotary_cannon", "Haven mechanical SFX reference port", "Parameterized stereo Rotary Autocannon (RAC5 burst & RAC barrel spin-up) with cyclic rotary muzzle barks, supersonic cracks, mechanical feed clatter, and multi-barrel cluster spin whir."),
        new("patches/haven/shell_casing.aqua", "haven", "shell_casing", "Haven mechanical SFX reference port", "Parameterized stereo Shell Casing Drop & Multi-Bounce Clink (SC1..SC9) with geometric restitution bounce train, fixed hollow canister and split-pair brass cylinder modes, separate rim/base excitation, and damped steel deck impact.")
    ];

    public static readonly IReadOnlyList<CultCachePatchClaimCard> PatchClaims =
    [
        PatchClaim("zyn/project-additive-lead/aquasynth", null, "ZynAddSubFX project-authored fixture", "tests/AquaSynth.Dsl.Tests/Fixtures/ZynAddSubFX/ProjectAuthored/additive-lead.xiz", "project-authored development fixture", "A layered additive lead expressed as named harmonic banks rather than anonymous partial piles.", "Zyn ADDsynth pressure for AquaSynth harmonic-bank syntax.", "pressure", "ReferenceRebuildCatalog.ZynRebuilds", MissingReceipt("tests/AquaSynth.Dsl.Tests/Fixtures/ZynAddSubFX/ProjectAuthored/additive-lead.xiz vs AquaSynth additive lead rebuild", "harmonic-bank naming and rebuild topology", "No accepted listening pass yet; Zyn oscillator phase/bandwidth and free-envelope timing remain contaminated.", "No witness yet. The card is still waiting for ears instead of paperwork."), "structural pressure only", ["not exact Zyn ADDsynth oscillator phase/bandwidth semantics", "not exact Zyn free-envelope timing"]),
        PatchClaim("zyn/project-pad-texture/aquasynth", null, "ZynAddSubFX project-authored fixture", "tests/AquaSynth.Dsl.Tests/Fixtures/ZynAddSubFX/ProjectAuthored/pad-texture.xiz", "project-authored development fixture", "A slow layered PAD texture with body, shimmer, air, and explicit spectral-cloud source authority.", "PAD syntax and FFT wavetable pressure.", "pressure", "artifacts/parity/zyn-pad-reference/<run>/ when optional Zyn oracle is installed", new CultCacheListeningReceipt("tests/AquaSynth.Dsl.Tests/Fixtures/ZynAddSubFX/ProjectAuthored/pad-texture.xiz vs project-authored AquaSynth pad-texture rebuild", "optional Zyn PAD render comparison, log-mel/envelope report, and manual listening pass on the latest angry-bees candidate", "Early ear pass rejected the candidate; no accepted receipt exists yet, and full Zyn PAD profile/randomness/pitch-zone behavior still contaminates the claim.", "The thing still swarmed instead of blooming, so the witness sent it back into the tank."), "optional Zyn PAD render comparison writes log-mel/envelope report", ["not full Zyn PAD profile/randomness/pitch-zone behavior", "not arbitrary Zyn free-envelope curves"]),
        PatchClaim("zyn/project-vocal-layer/aquasynth", null, "ZynAddSubFX project-authored fixture", "tests/AquaSynth.Dsl.Tests/Fixtures/ZynAddSubFX/ProjectAuthored/vocal-layer.xiz", "project-authored development fixture", "A layered vocal-ish synth where air, body, and breath remain inspectable sound objects.", "Formant/layer pressure before the full speech lane.", "pressure", "ReferenceRebuildCatalog.ZynRebuilds", MissingReceipt("tests/AquaSynth.Dsl.Tests/Fixtures/ZynAddSubFX/ProjectAuthored/vocal-layer.xiz vs AquaSynth vocal-layer rebuild", "formant/layer pressure structure", "No accepted listening pass yet; Zyn kit-item/effect routing and moving formant behavior remain contaminated.", "No witness yet. It may sing, or it may commit fraud in a choir robe."), "structural pressure only", ["no exact Zyn kit-item/effect routing", "formant motion remains approximate"]),
        PatchClaim("pink-trombone/current-aquasynth-graph", null, "Pink Trombone modular waveguide", "src/AquaSynth.Core/PinkTromboneReference.cs", "MIT source-readable parity pressure", "AquaSynth expresses the PT pressure lane as typed acoustic graph records rather than a source-filter proxy.", "Speech anatomy pressure for the graph-native vocal tract.", "pressure", "PinkTromboneLogMelParityTests graph artifacts", MissingReceipt("Pink Trombone reference renderer versus AquaSynth typed acoustic graph rebuild", "typed acoustic graph lowering, log-mel reports, and user listening corrections", "No accepted speech witness yet; closure/contact state and source impedance remain contaminated.", "The old proxy is dead. The graph still has to earn its aria."), "structural graph lowering plus non-passing log-mel pressure", ["not intelligible speech parity yet", "closure/contact pressure storage remains incomplete", "glottal source is bounded but not exact PT LF coefficients"]),
        PatchClaim("dx7/algo32-additive-organ/aquasynth", "patches/dx7/algorithm-32-additive-organ.aqua", "DX7 algorithm topology", "in-code topology reference", "derived structural reference", "DX7 algorithm 32 as the easy six-carrier additive case.", "Operator topology pressure where AquaSynth should avoid inventing FM machinery it does not need.", "sketch", "parser/export tests", MissingReceipt("patches/dx7/algorithm-32-additive-organ.aqua against DX7 algorithm 32 topology notes", "parser/export structure checks for six visible carriers", "No listening claim exists; DX7 envelope execution and ROM output compensation still contaminate any audible verdict.", "No witness yet. This one is still topology paperwork pretending to be a sound."), "structural tests only", ["not exact DX7 envelope execution", "not ROM output compensation"]),
        PatchClaim("dx7/algo8-bright-pair/aquasynth", "patches/dx7/algorithm-8-bright-pair.aqua", "DX7 algorithm topology", "in-code topology reference", "derived structural reference", "DX7 algorithm 8 as an explicit AquaSynth operator graph with visible modulation routes.", "Operator graph pressure for summed stacks and feedback.", "pressure", "parser/export tests", MissingReceipt("patches/dx7/algorithm-8-bright-pair.aqua against DX7 algorithm 8 topology notes", "operator-graph route layout, summed stack structure, and feedback ownership", "No accepted listening pass exists; DX7 feedback calibration and exact EG execution still contaminate the audible claim.", "No witness yet. The graph reads clean, but nobody has signed off on the bite."), "structural tests only", ["not calibrated DX7 feedback register", "not exact DX7 EG"]),
        PatchClaim("dx7/public-domain-mc-mm-5-3/aquasynth", "patches/dx7/public-domain-mc-mm-5-3.aqua", "Dexed/dexed-py render of public-domain DX7 SysEx", "tests/AquaSynth.Dsl.Tests/Fixtures/Dx7/PublicDomain/analog1.syx#13", "public-domain development fixture; not packaged", "A short C3-derived sine-like DX7 voice rebuilt as an AquaSynth parity rung.", "Lawful rendered-audio parity proof for the DX7 lane.", "parity", "Dx7ReferenceParityTests optional dexed-py/Faust render report", new CultCacheListeningReceipt("tests/AquaSynth.Dsl.Tests/Fixtures/Dx7/PublicDomain/analog1.syx#13 versus patches/dx7/public-domain-mc-mm-5-3.aqua", "Dexed reference render, Faust candidate render, log-mel/envelope gate, and manual parity listening", "Metrics pass, but operator-level execution is still not exact DX7 and the receipt does not claim keyboard-feel parity.", "The rebuilt tone bites close enough to the reference to count, even if the machinery under the hood is still wearing AquaSynth clothes."), "score>=0.75 log_mel<0.12 envelope<0.10", ["matches rendered behavior, not exact operator-level execution", "uses AquaSynth ADSR timing matched to audio"]),
        PatchClaim("dx7/public-domain-prc-synth1-calibrated/aquasynth", "patches/dx7/public-domain/prc-synth1-calibrated.aqua", "Dexed/dexed-py render of public-domain DX7 SysEx", "tests/AquaSynth.Dsl.Tests/Fixtures/Dx7/PublicDomain/analog1.syx#17", "public-domain development fixture; not packaged", "A hard DX7 stacked-FM calibration probe that should keep body, attack, and harmonic grit believable.", "DX7 calibration pressure for route scaling, feedback, detune, operator levels, and envelope shape.", "pressure", "artifacts/parity/dx7-prc-synth1/<run>/ when optional dexed-py and Faust are installed", new CultCacheListeningReceipt("tests/AquaSynth.Dsl.Tests/Fixtures/Dx7/PublicDomain/analog1.syx#17 versus patches/dx7/public-domain/prc-synth1-calibrated.aqua", "timestamped Dexed/Faust render artifacts, calibration reports, and repeated user listening corrections recorded in state/scratch.md", "The claim remains contaminated by approximate DX7 EG behavior and unresolved hard-target drift; this is pressure, not accepted parity.", "Under the fingers it keeps some body and grit now, but it still lies about the attack when you stop being polite to it."), "latest recorded calibrated probe: log-mel around 0.17-0.24 depending rung; pressure target, not accepted parity", ["DX7 EG remains approximated", "hard target still calibration pressure"])
    ];

    public static readonly IReadOnlyList<CultCacheSpeechClaimCard> SpeechClaims =
    [
        new("speech/espeak-ng-tiny-workout", new("a, pa, ta, ka, sa, ma", "tests/AquaSynth.Dsl.Tests/EspeakNgGradientDescentTests.cs", "eSpeak NG when ESPEAK_NG or espeak/espeak-ng is installed"), new("neutral human-ish tract controller profile", ["bilabial stop pressure", "alveolar stop pressure", "velar stop pressure", "sibilant turbulence", "nasal velum opening", "open vowel baseline"]), new("AquaSynth should learn a tiny speech-control mapping against generated reference speech instead of hand-filled target paperwork.", "First curriculum rung for Weksa IPA/phonetic utterance rendering."), "pressure", new("artifacts/parity/espeak-ng-gradient-descent/<timestamp>-tiny/training-report.md when eSpeak NG is installed", MissingReceipt("eSpeak NG tiny workout reference utterances versus learned AquaSynth tiny curriculum outputs", "training-loss reduction, rendered utterance artifacts, and curriculum pressure listening", "No accepted human speech witness exists; intelligibility is still weak and the supervision remains eSpeak-shaped.", "No witness yet. The machine is learning mouth shapes, not earning applause."), "optional fixture asserts chained learning loss reduction and records log-mel means", ["not intelligible AquaSynth speech yet", "reference supervision still eSpeak-shaped"])),
        new("speech/compiled-faust-loss-surface", new("controller-output vector from learned phonetic pipeline", "SpeechBackpropagationPipeline + VocalTractNeuralMapper", "compiled native Faust speech-loss probe"), new("current minimal controllable speech synth; future curriculum target slot", ["all neural mapper outputs exported as speech/output/N controls", "cutoff clamped below Nyquist", "candidate batches render without recompiling DSP"]), new("The optimizer can blast many controller attempts through one compiled Faust surface and climb toward a reference match.", "Curriculum learning loss surface before richer anatomy and parity targets."), "proof", new("CompiledFaustRenderedSpeechLossSurfaceReusesOnePatchWithExportedOutputKnobsWhenToolchainIsAvailable", MissingReceipt("compiled Faust speech-loss probe candidates against the current reference target", "exported speech/output/N controls, batch render reuse, and loss-surface sanity checks", "This is still optimizer plumbing only; gradients are finite-difference and the synth rung is minimal.", "It does not sing yet. It just proves the lab bench is wired correctly."), "opt-in native batch proof renders multiple candidates through one compiled patch and checks lower loss for closer controls", ["finite-difference controller gradient, not analytic Faust DSP gradient", "minimal synth rung, not full vocal tract"]))
    ];

    private static CultCacheListeningReceipt MissingReceipt(
        string subject,
        string touchedSurface,
        string remainingContamination,
        string witnessSentence) =>
        new(subject, touchedSurface, remainingContamination, witnessSentence);

    private static CultCachePatchClaimCard PatchClaim(
        string id,
        string? patchPath,
        string synthOrSource,
        string fixtureOrArtifact,
        string licenseScope,
        string perceptualClaim,
        string useContext,
        string tier,
        string latestRenderArtifact,
        CultCacheListeningReceipt latestListeningReceipt,
        string metricSummary,
        IReadOnlyList<string> knownLies) =>
        new(
            id,
            patchPath,
            new CultCacheReferenceTruth(synthOrSource, fixtureOrArtifact, licenseScope),
            new CultCacheIntentTruth(perceptualClaim, useContext),
            tier,
            new CultCacheProofTruth(latestRenderArtifact, latestListeningReceipt, metricSummary, [.. knownLies]));
}
