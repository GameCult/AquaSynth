using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AquaSynth.Dsl;

public sealed record FaustExportOptions(string Name = "aquasynth_patch", bool Stereo = false, bool DebugProbeUi = false, int SampleRate = 48000);

public sealed record FaustExport(string Source, IReadOnlyList<string> Warnings);

public static partial class FaustEmitter
{
    public static FaustExport EmitScript(string script, FaustExportOptions? options = null) =>
        Emit(PatchScript.Parse(script), options ?? new FaustExportOptions());

    public static FaustExport Emit(SynthPatch patch, FaustExportOptions? options = null)
    {
        options ??= new FaustExportOptions();
        var hasDspOutput = !string.IsNullOrWhiteSpace(patch.DspOutput);
        if (patch.Voices.Count == 0 && patch.SpectralBanks.Count == 0 && patch.OperatorGraphs.Count == 0 && !hasDspOutput) throw new ArgumentException("cannot export an empty patch", nameof(patch));

        var warnings = new List<string>();
        var parameters = new ParameterMap(patch, warnings);
        var source = new StringBuilder();
        source.AppendLine("import(\"stdfaust.lib\");");
        source.AppendLine($"declare name \"{Escape(options.Name)}\";");
        source.AppendLine($"declare options \"{FaustOptions(patch.Playback)}\";");
        EmitDspImports(source, patch);
        source.AppendLine();
        source.AppendLine("time = ba.time / ma.SR;");
        if (patch.Repeat is { } repeat)
        {
            var interval = parameters.Expression("/patch/repeat", repeat.IntervalSeconds);
            // sfxr's repeat restarts the pitch slide and the arpeggio, not the envelope: age keeps running, the voices wrap their pitch age.
            source.AppendLine($"repeat_interval = {interval};");
        }
        source.AppendLine("age = time;");
        source.AppendLine("clip01(x) = min(1.0, max(0.0, x));");
        source.AppendLine("wrap01(x) = x - floor(x);");
        source.AppendLine("slew(rate,x) = x : *(1.0 - exp((0.0 - max(0.0001, rate)) / ma.SR)) : + ~ *(exp((0.0 - max(0.0001, rate)) / ma.SR));");
        if (!hasDspOutput || (patch.SoftClipExplicit && patch.SoftClip) || UsesManualSoftclip(patch))
        {
            source.AppendLine("softclip(x) = ma.tanh(x * 1.35);");
        }
        source.AppendLine("fold(x) = 2.0 * abs(2.0 * (x / 4.0 - floor(x / 4.0)) - 1.0) - 1.0;");
        source.AppendLine("release_start(a,d,g) = max(g, a + d);");
        source.AppendLine("oneshot_adsr_at(t,a,d,s,r,g) = select2(t < a, select2(t < a + d, select2(t < release_start(a,d,g), select2(t < release_start(a,d,g) + r, 0.0, s * (1.0 - (t - release_start(a,d,g)) / max(0.0001, r))), s), 1.0 - (1.0 - s) * ((t - a) / max(0.0001, d))), t / max(0.0001, a));");
        source.AppendLine("oneshot_adsr(a,d,s,r,g) = oneshot_adsr_at(age,a,d,s,r,g);");
        source.AppendLine("seg(t,t0,d,a,b) = a + (b - a) * clip01((t - t0) / max(0.0001, d));");
        source.AppendLine("bez(t,a,b,c,d) = (1.0 - t) * (1.0 - t) * (1.0 - t) * a + 3.0 * (1.0 - t) * (1.0 - t) * t * b + 3.0 * (1.0 - t) * t * t * c + t * t * t * d;");
        source.AppendLine("seg_bez(t,t0,d,a,b,c,e) = bez(clip01((t - t0) / max(0.0001, d)), a, b, c, e);");
        source.AppendLine("smooth01(x) = clip01(x) * clip01(x) * (3.0 - 2.0 * clip01(x));");
        // si.smoo starts every control at 0 and climbs to it: a word began with the tract shut, the vowel weights at 0 and the source off,
        // and the first ~100 ms of every render were that climb (the level rose 40 dB over the first 100 ms of an isolated vowel, and
        // the bandwidths fell from ~300 Hz to 90). smoo_from starts at its input and smooths from there. smoo_init is si.smoo's own
        // pole (1 - 44.1 / SR, a 22.7 ms time constant), so live control moves exactly as fast as before; only the start differs.
        // Started at its input a constant control holds there to the bit; started at 0 (si.smoo, si.smooth) it stalls 1e-5 to 5e-5 short of it,
        // in either way of writing the step. The source's pitch-ratio smoother starts at its input for that reason: from 0 the 2744 Hz alias
        // source ran 0.12 Hz flat and leaked its harmonics into the alias measurement.
        source.AppendLine("smoo_from(pole, x) = loop ~ _ with { loop(prev) = select2(1 - 1', prev * pole + x * (1.0 - pole), x); };");
        source.AppendLine("smoo_init(x) = smoo_from(1.0 - 44.1 / ma.SR, x);");
        source.AppendLine("seg_smooth(t,t0,d,a,b) = a + (b - a) * smooth01((t - t0) / max(0.0001, d));");
        source.AppendLine("seg_exp(t,t0,d,a,b) = exp(log(max(0.00001, a)) + (log(max(0.00001, b)) - log(max(0.00001, a))) * clip01((t - t0) / max(0.0001, d)));");
        source.AppendLine("seg_curve(c,t,t0,d,a,b) = select2(c < 0.5, seg_exp(t,t0,d,a,b), seg(t,t0,d,a,b));");
        source.AppendLine("rl_release_start(r1,r2,r3,g) = max(g, r1 + r2 + r3);");
        source.AppendLine("rl4_env_from_at(t,s0,r1,l1,c1,r2,l2,c2,r3,l3,c3,r4,l4,c4,g) = select2(t < r1, select2(t < r1 + r2, select2(t < r1 + r2 + r3, select2(t < rl_release_start(r1,r2,r3,g), select2(t < rl_release_start(r1,r2,r3,g) + r4, l4, seg_curve(c4, t, rl_release_start(r1,r2,r3,g), r4, l3, l4)), l3), seg_curve(c3, t, r1 + r2, r3, l2, l3)), seg_curve(c2, t, r1, r2, l1, l2)), seg_curve(c1, t, 0, r1, s0, l1));");
        source.AppendLine("rl4_env_at(t,r1,l1,c1,r2,l2,c2,r3,l3,c3,r4,l4,c4,g) = rl4_env_from_at(t,0.0,r1,l1,c1,r2,l2,c2,r3,l3,c3,r4,l4,c4,g);");
        source.AppendLine("rl4_env_from(s0,r1,l1,c1,r2,l2,c2,r3,l3,c3,r4,l4,c4,g) = rl4_env_from_at(age,s0,r1,l1,c1,r2,l2,c2,r3,l3,c3,r4,l4,c4,g);");
        source.AppendLine("rl4_env(r1,l1,c1,r2,l2,c2,r3,l3,c3,r4,l4,c4,g) = rl4_env_at(age,r1,l1,c1,r2,l2,c2,r3,l3,c3,r4,l4,c4,g);");
        source.AppendLine("lfo_sin(hz, phase) = sin(2.0 * ma.PI * (age * hz + phase));");
        source.AppendLine("lfo_tri(hz, phase) = 1.0 - 4.0 * abs((age * hz + phase - floor(age * hz + phase)) - 0.5);");
        source.AppendLine("lfo_sq(hz, phase) = select2((age * hz + phase - floor(age * hz + phase)) < 0.5, -1.0, 1.0);");
        source.AppendLine("lfo_hold(hz, phase) = no.noise : ba.latch(os.oscrs(hz));");
        source.AppendLine();

        var hostPlayback = UsesHostPlayback(patch.Playback);
        if (hostPlayback)
        {
            EmitPlaybackControls(source, patch.Playback);
            source.AppendLine();
        }

        EmitParameterControls(source, patch, parameters);
        if (patch.Parameters.Count > 0)
        {
            source.AppendLine();
        }

        EmitControlSurfaces(source, patch, parameters);
        if (patch.ControlSurfaces.Count > 0)
        {
            source.AppendLine();
        }

        foreach (var (target, name) in ModTargets)
        {
            source.AppendLine($"patch_mod_{name} = {ModExpressionForTarget(patch.Controls, target)};");
        }
        source.AppendLine();

        var voices = new List<string>();
        for (var i = 0; i < patch.Voices.Count; i++)
        {
            var name = $"voice_{i}";
            EmitVoice(source, patch, patch.Voices[i], VoicePath(i), name, parameters, warnings, options);
            voices.Add(name);
        }
        for (var i = 0; i < patch.SpectralBanks.Count; i++)
        {
            var name = $"spectral_{i}";
            EmitSpectralBank(source, patch, patch.SpectralBanks[i], i, name, parameters, warnings, options);
            voices.Add(name);
        }
        for (var i = 0; i < patch.OperatorGraphs.Count; i++)
        {
            var name = $"opgraph_{i}";
            EmitOperatorGraph(source, patch.Playback, patch.OperatorGraphs[i], name, parameters, warnings);
            voices.Add(name);
        }

        if (patch.DspNodes.Count > 0)
        {
            EmitDspNodes(source, patch, parameters);
        }

        if (hasDspOutput)
        {
            EmitDspProcess(source, patch, parameters, options, hostPlayback);
            return new FaustExport(source.ToString(), warnings);
        }

        var mix = voices.Count == 0 ? "0.0" : string.Join(" + ", voices);
        var final = $"({mix}) * {parameters.Expression("/patch/gain", patch.Gain)}";
        if (hostPlayback) final = $"({final}) * gain";
        if (patch.SoftClip) final = $"softclip({final})";
        var unbound = parameters.UnboundParameterIds().ToList();
        if (unbound.Count > 0)
        {
            final = $"({final}) + 0.0 * ({string.Join(" + ", unbound)})";
        }
        source.AppendLine(options.Stereo ? $"process = {final} <: _,_;" : $"process = {final};");
        return new FaustExport(source.ToString(), warnings);
    }

    private static void EmitParameterControls(StringBuilder source, SynthPatch patch, ParameterMap parameters)
    {
        for (var i = 0; i < patch.Parameters.Count; i++)
        {
            var parameter = patch.Parameters[i];
            var parameterId = ParameterIdentifier(i);
            var curve = patch.ControlCurves.FirstOrDefault(candidate => candidate.ParameterPath.Equals(parameter.Path, StringComparison.OrdinalIgnoreCase));
            if (curve is null)
            {
                if (parameters.IsDspOnlyParameter(parameter.Path))
                {
                    var slider = $"hslider(\"{Escape(parameter.Path)}\", {F(parameter.Default)}, {F(parameter.Min)}, {F(parameter.Max)}, {F(parameter.Step)})";
                    var smoothed = parameter.AutomationRate.Equals("instant", StringComparison.OrdinalIgnoreCase)
                        ? slider
                        : $"smoo_init({slider})";
                    source.AppendLine($"{parameterId} = {smoothed};");
                }
                else
                {
                    source.AppendLine($"{parameterId} = hslider(\"{Escape(parameter.Path)}\", {F(parameter.Default)}, {F(parameter.Min)}, {F(parameter.Max)}, {F(parameter.Step)}) : si.smoo;");
                }
                continue;
            }

            var baseId = $"{parameterId}_base";
            var curveId = $"{parameterId}_curve";
            var depthId = $"{parameterId}_curve_depth";
            source.AppendLine($"{baseId} = hslider(\"{Escape(parameter.Path)}\", {F(parameter.Default)}, {F(parameter.Min)}, {F(parameter.Max)}, {F(parameter.Step)}) : si.smoo;");
            EmitControlCurve(source, curve, parameter, curveId);
            source.AppendLine($"{depthId} = hslider(\"/curves/{Escape(curve.Name)}/depth\", {F(Math.Clamp(curve.Depth, 0, 1))}, 0, 1, 0.001) : si.smoo;");
            var blended = curve.Mode == ControlCurveMode.Add
                ? $"{baseId} + ({curveId}_value - {F(parameter.Default)}) * {depthId}"
                : $"{baseId} * (1.0 - {depthId}) + {curveId}_value * {depthId}";
            source.AppendLine($"{parameterId} = min({F(parameter.Max)}, max({F(parameter.Min)}, {blended}));");
        }
    }

    private static void EmitControlSurfaces(StringBuilder source, SynthPatch patch, ParameterMap parameters)
    {
        for (var i = 0; i < patch.ControlSurfaces.Count; i++)
        {
            var surface = patch.ControlSurfaces[i];
            var id = ControlSurfaceIdentifier(i);
            var baseId = $"{id}_base";
            var normalized = $"{id}_normalized";
            var physical = $"{id}_physical";
            var publicControl = $"hslider(\"{Escape(surface.Path)}\", {F(surface.DefaultNormalized)}, 0, 1, 0.001) : smoo_init";
            var boundControl = parameters.TryBindingExpression(surface.FieldPath, out var bindingExpression)
                ? $"clip01(({bindingExpression} - {F(surface.MinValue)}) / max(0.000001, {F(surface.MaxValue - surface.MinValue)}))"
                : publicControl;
            source.AppendLine($"{baseId} = {boundControl};");

            var splines = ControlSplineTimeline.SurfaceSplines(patch.ControlSplines, surface.Path);
            if (splines.Length == 0)
            {
                source.AppendLine($"{normalized} = clip01({baseId});");
            }
            else
            {
                var terms = new List<string>();
                for (var splineIndex = 0; splineIndex < splines.Length; splineIndex++)
                {
                    var spline = splines[splineIndex];
                    var splineId = $"{id}_spline_{splineIndex}";
                    EmitControlSpline(source, spline, splineId, surface.DefaultNormalized);
                    var depth = $"{splineId}_depth";
                    source.AppendLine($"{depth} = hslider(\"/splines/{Escape(spline.Name)}/depth\", 1, 0, 1, 0.001) : smoo_init;");
                    terms.Add($"(({splineId}_value - {F(surface.DefaultNormalized)}) * {depth})");
                }

                source.AppendLine($"{normalized} = clip01({baseId} + {string.Join(" + ", terms)});");
            }

            source.AppendLine($"{physical} = {F(surface.MinValue)} + ({F(surface.MaxValue - surface.MinValue)}) * {normalized};");
            parameters.BindSurface(surface.FieldPath, physical);
        }
    }

    private static void EmitControlSpline(StringBuilder source, ControlSpline spline, string splineId, float fallback)
    {
        var points = spline.Points.OrderBy(point => point.TimeSeconds).ToArray();
        if (points.Length == 0)
        {
            source.AppendLine($"{splineId}_value = {F(fallback)};");
            return;
        }

        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            source.AppendLine($"{splineId}_p{i}_time = hslider(\"/splines/{Escape(spline.Name)}/{i}/time\", {F(point.TimeSeconds)}, 0, 120, 0.001);");
            source.AppendLine($"{splineId}_p{i}_value = hslider(\"/splines/{Escape(spline.Name)}/{i}/value\", {F(Math.Clamp(point.Value, 0, 1))}, 0, 1, 0.001) : smoo_init;");
            source.AppendLine($"{splineId}_p{i}_out_time = hslider(\"/splines/{Escape(spline.Name)}/{i}/out_time\", {F(Math.Max(0, point.OutTimeOffsetSeconds))}, 0, 10, 0.001);");
            source.AppendLine($"{splineId}_p{i}_out_value = hslider(\"/splines/{Escape(spline.Name)}/{i}/out_value\", {F(point.OutValue == 0 ? point.Value : Math.Clamp(point.OutValue, 0, 1))}, 0, 1, 0.001) : smoo_init;");
            source.AppendLine($"{splineId}_p{i}_in_time = hslider(\"/splines/{Escape(spline.Name)}/{i}/in_time\", {F(Math.Max(0, point.InTimeOffsetSeconds))}, 0, 10, 0.001);");
            source.AppendLine($"{splineId}_p{i}_in_value = hslider(\"/splines/{Escape(spline.Name)}/{i}/in_value\", {F(point.InValue == 0 ? point.Value : Math.Clamp(point.InValue, 0, 1))}, 0, 1, 0.001) : smoo_init;");
        }

        if (points.Length == 1)
        {
            source.AppendLine($"{splineId}_value = {splineId}_p0_value;");
            return;
        }

        var lastPoint = points.Length - 1;
        var lastTime = Math.Max(points[^1].TimeSeconds, 0.0001f);
        var splineTime = spline.Loop
            ? $"wrap01(age / {F(lastTime)}) * {F(lastTime)}"
            : "age";
        var expression = $"{splineId}_p{lastPoint}_value";
        for (var i = points.Length - 2; i >= 0; i--)
        {
            var from = $"{splineId}_p{i}";
            var to = $"{splineId}_p{i + 1}";
            var segment = spline.Interpolation switch
            {
                ControlSplineInterpolation.Hold => $"{from}_value",
                ControlSplineInterpolation.Linear => $"seg({splineTime}, {from}_time, max(0.0001, {to}_time - {from}_time), {from}_value, {to}_value)",
                _ => $"seg_bez({splineTime}, {from}_time, max(0.0001, {to}_time - {from}_time), {from}_value, {from}_out_value, {to}_in_value, {to}_value)"
            };
            expression = $"select2({splineTime} < {to}_time, {expression}, {segment})";
        }

        source.AppendLine($"{splineId}_value = clip01({expression});");
    }

    private static void EmitControlCurve(StringBuilder source, ControlCurve curve, PatchParameter parameter, string curveId)
    {
        var points = curve.Points
            .OrderBy(point => point.TimeSeconds)
            .ToArray();
        var lastTime = Math.Max(points[^1].TimeSeconds, 0.0001f);
        var scaledTime = $"max(0.0, age * {F(curve.TimeScale)} - {F(curve.TimeOffsetSeconds)})";
        var curveTime = curve.Loop && points.Length > 1
            ? $"wrap01(({scaledTime}) / {F(lastTime)}) * {F(lastTime)}"
            : scaledTime;
        source.AppendLine($"{curveId}_time = {curveTime};");
        source.AppendLine($"{curveId}_value = {ControlCurveValueExpression(curveId, points, curve.Interpolation, parameter.Default)};");
    }

    private static string ControlCurveValueExpression(
        string curveId,
        IReadOnlyList<ControlCurvePoint> points,
        ControlCurveInterpolation interpolation,
        float fallback)
    {
        if (points.Count == 0) return F(fallback);
        if (points.Count == 1) return F(points[0].Value);

        var expression = F(points[^1].Value);
        for (var i = points.Count - 2; i >= 0; i--)
        {
            var from = points[i];
            var to = points[i + 1];
            var segment = interpolation switch
            {
                ControlCurveInterpolation.Hold => F(from.Value),
                ControlCurveInterpolation.Smooth => $"seg_smooth({curveId}_time, {F(from.TimeSeconds)}, {F(Math.Max(0.0001f, to.TimeSeconds - from.TimeSeconds))}, {F(from.Value)}, {F(to.Value)})",
                _ => $"seg({curveId}_time, {F(from.TimeSeconds)}, {F(Math.Max(0.0001f, to.TimeSeconds - from.TimeSeconds))}, {F(from.Value)}, {F(to.Value)})"
            };
            expression = $"select2({curveId}_time < {F(to.TimeSeconds)}, {expression}, {segment})";
        }

        return expression;
    }

    private static string FaustOptions(Playback playback)
    {
        var voices = playback.Mode == PlaybackMode.Poly ? Math.Max(1, playback.Voices) : 1;
        var midi = playback.Midi || playback.Mode == PlaybackMode.Poly ? "[midi:on]" : "";
        return $"{midi}[nvoices:{voices}]";
    }

    private static bool UsesHostPlayback(Playback playback) =>
        playback.Midi || playback.Mode is PlaybackMode.Mono or PlaybackMode.Poly;

    private static void EmitPlaybackControls(StringBuilder source, Playback playback)
    {
        source.AppendLine($"freq = nentry(\"freq\", {F(playback.FrequencyHz)}, 20, 20000, 0.01) : si.smoo;");
        source.AppendLine($"gain = nentry(\"gain\", {F(playback.Gain)}, 0, 1, 0.001) : si.smoo;");
        source.AppendLine("gate = button(\"gate\");");
    }

    private static void EmitVoice(
        StringBuilder source,
        SynthPatch patch,
        Voice voice,
        string ownerPath,
        string name,
        ParameterMap parameters,
        List<string> warnings,
        FaustExportOptions options,
        string? oscillatorOverride = null)
    {
        if (voice.Filter.LowPassResonance != 0 ||
            voice.Filter.LowPassQ != 0 ||
            parameters.IsBound(OwnerField(ownerPath, "filter/resonance")) ||
            parameters.IsBound(OwnerField(ownerPath, "filter/lpf_q")))
        {
            warnings.Add($"{name}: low-pass resonance is approximated with Faust resonlp");
        }

        var pitch = ModExpressionForTarget(voice.Modulators, ModTarget.Pitch);
        var duty = ModExpressionForTarget(voice.Modulators, ModTarget.Duty);
        var gain = ModExpressionForTarget(voice.Modulators, ModTarget.Gain);
        var noise = ModExpressionForTarget(voice.Modulators, ModTarget.Noise);
        var drive = ModExpressionForTarget(voice.Modulators, ModTarget.Drive);
        var fold = ModExpressionForTarget(voice.Modulators, ModTarget.Fold);
        var fmIndexMod = ModExpressionForTarget(voice.Modulators, ModTarget.FmIndex);
        var formant = ModExpressionForTarget(voice.Modulators, ModTarget.FormantMix);
        var lpfMod = ModExpressionForTarget(voice.Modulators, ModTarget.LowPass);
        var hpfMod = ModExpressionForTarget(voice.Modulators, ModTarget.HighPass);
        var voiceAge = $"{name}_age";
        source.AppendLine(voice.Note.TriggerIntervalSeconds > 0
            ? $"{voiceAge} = wrap01(age / {F(voice.Note.TriggerIntervalSeconds)}) * {F(voice.Note.TriggerIntervalSeconds)};"
            : $"{voiceAge} = age;");

        var pitchAge = patch.Repeat is null ? voiceAge : $"{name}_pitch_age";
        if (patch.Repeat is not null) source.AppendLine($"{pitchAge} = {voiceAge} - floor({voiceAge} / repeat_interval) * repeat_interval;");

        var minFreq = parameters.Expression(OwnerField(ownerPath, "pitch/min_freq"), voice.Pitch.MinFrequencyHz);
        var noteFreq = NoteFrequencyExpression(source, patch.Playback, voice.Note, name, OwnerField(ownerPath, "note/frequency"), parameters);
        var noteGate = NoteGateExpression(source, patch.Playback, voice.Note, name, OwnerField(ownerPath, "note/gate"), parameters);
        var pitchRamp = parameters.Expression(OwnerField(ownerPath, "pitch/ramp"), voice.Pitch.RampPerSecond);
        var pitchDelta = parameters.Expression(OwnerField(ownerPath, "pitch/delta"), voice.Pitch.DeltaRampPerSecond);
        var vibratoDepth = parameters.Expression(OwnerField(ownerPath, "pitch/vibrato"), voice.Pitch.VibratoDepth);
        var vibratoHz = parameters.Expression(OwnerField(ownerPath, "pitch/vibrato_hz"), voice.Pitch.VibratoHz);
        var vibratoDelay = parameters.Expression(OwnerField(ownerPath, "pitch/vibrato_delay"), voice.Pitch.VibratoDelaySeconds);
        var baseFreq = $"max({minFreq}, {noteFreq} * pow(2.0, {pitchRamp} * {pitchAge} + 0.5 * {pitchDelta} * {pitchAge} * {pitchAge}))";
        var hasVibrato = voice.Pitch.VibratoDepth != 0 && voice.Pitch.VibratoHz > 0 ||
                         parameters.IsBound(OwnerField(ownerPath, "pitch/vibrato")) ||
                         parameters.IsBound(OwnerField(ownerPath, "pitch/vibrato_hz"));
        var vibrato = hasVibrato
            ? $" * (1.0 + select2({voiceAge} < {vibratoDelay}, 0.0, sin(2.0 * ma.PI * ({voiceAge} - {vibratoDelay}) * {vibratoHz}) * {vibratoDepth}))"
            : "";
        var arpeggio = voice.Arpeggio is null
            ? "1.0"
            : $"select2({pitchAge} < {parameters.Expression(OwnerField(ownerPath, "arpeggio/delay"), voice.Arpeggio.DelaySeconds)}, {parameters.Expression(OwnerField(ownerPath, "arpeggio/multiplier"), voice.Arpeggio.Multiplier)}, 1.0)";
        var frequency = $"(({baseFreq}){vibrato}) * {arpeggio} * pow(2.0, patch_mod_pitch + {pitch})";
        var dutyExpression = $"clip01({parameters.Expression(OwnerField(ownerPath, "osc/duty"), voice.Oscillator.Duty)} + {parameters.Expression(OwnerField(ownerPath, "duty/ramp"), voice.Duty.RampPerSecond)} * {voiceAge} + patch_mod_duty + {duty})";
        var fmIndex = $"max(0.0, {parameters.Expression(OwnerField(ownerPath, "fm/index"), voice.Fm.Index)} + patch_mod_fm_index + {fmIndexMod}) * {FmDecay(parameters.Expression(OwnerField(ownerPath, "fm/decay"), voice.Fm.IndexDecaySeconds), voice.Fm.IndexDecaySeconds, parameters.IsBound(OwnerField(ownerPath, "fm/decay")), voiceAge)}";
        var oscillator = oscillatorOverride ??
                        (voice.VocalNetwork is { } vocalNetwork
                             ? VocalNetworkExpression(source, patch, vocalNetwork, ownerPath, name, frequency, parameters, warnings, options)
                             : voice.Tract is not null && voice.AcousticNetwork is { } tractGraph
                             ? AcousticNetworkExpression(source, patch, tractGraph, ownerPath, name, frequency, parameters, warnings, options)
                             : voice.Tract is not null
                             ? MissingGraphTractExpression(source, warnings, name)
                             : voice.AcousticNetwork is { } acousticNetwork
                             ? AcousticNetworkExpression(source, patch, acousticNetwork, ownerPath, name, frequency, parameters, warnings, options)
                             : OscillatorExpression(patch, voice, ownerPath, frequency, dutyExpression, fmIndex, parameters));
        var envelope = voice.RateLevelEnvelope is not null
            ? RateLevelEnvelopeExpression(voice.RateLevelEnvelope, noteGate, voiceAge)
            : EnvelopeExpression(
                voice.Envelope,
                noteGate,
                UsesHostPlayback(patch.Playback) || voice.Note.Source == NoteSource.Host,
                voiceAge,
                field => parameters.Expression(OwnerField(ownerPath, field), field switch
                {
                    "env/attack" => voice.Envelope.AttackSeconds,
                    "env/decay" => voice.Envelope.DecaySeconds,
                    "env/sustain_level" => voice.Envelope.SustainLevel,
                    "env/release" => voice.Envelope.ReleaseSeconds,
                    _ => throw new ArgumentOutOfRangeException(nameof(field), field, null)
                }));
        var tremoloDepth = parameters.Expression(OwnerField(ownerPath, "color/tremolo"), Math.Clamp(voice.Color.TremoloDepth, 0, 1));
        var tremoloHz = parameters.Expression(OwnerField(ownerPath, "color/tremolo_hz"), voice.Color.TremoloHz);
        var hasTremolo = voice.Color.TremoloDepth > 0 && voice.Color.TremoloHz > 0 ||
                         parameters.IsBound(OwnerField(ownerPath, "color/tremolo")) ||
                         parameters.IsBound(OwnerField(ownerPath, "color/tremolo_hz"));
        var tremolo = hasTremolo
            ? $" * (1.0 - {tremoloDepth} * (0.5 + 0.5 * lfo_sin({tremoloHz}, 0.0)))"
            : "";
        var noiseMix = $"clip01({parameters.Expression(OwnerField(ownerPath, "color/noise"), voice.Color.NoiseMix)} + patch_mod_noise + {noise})";
        var driveExpression = $"clip01({parameters.Expression(OwnerField(ownerPath, "color/drive"), voice.Color.Drive)} + patch_mod_drive + {drive})";
        var foldExpression = $"clip01({parameters.Expression(OwnerField(ownerPath, "color/fold"), voice.Color.Fold)} + patch_mod_fold + {fold})";
        var formantMix = $"clip01({parameters.Expression(OwnerField(ownerPath, "color/formant_mix"), voice.Color.FormantMix)} + patch_mod_formant_mix + {formant})";
        var lpfEnvelope = voice.Filter.LowPassEnvelope is { } filterEnvelope
            ? $" + {RateLevelEnvelopeExpression(filterEnvelope, noteGate, voiceAge)}"
            : "";
        var hpfEnvelope = voice.Filter.HighPassEnvelope is { } highPassEnvelope
            ? $" + {RateLevelEnvelopeExpression(highPassEnvelope, noteGate, voiceAge)}"
            : "";
        var lpf = $"clip01({parameters.Expression(OwnerField(ownerPath, "filter/lpf"), voice.Filter.LowPass)} * (1.0 + {parameters.Expression(OwnerField(ownerPath, "filter/lpf_ramp"), voice.Filter.LowPassRamp)} * {voiceAge} * 1.8){lpfEnvelope} + patch_mod_lpf + {lpfMod})";
        var hpf = $"clip01({parameters.Expression(OwnerField(ownerPath, "filter/hpf"), voice.Filter.HighPass)} * (1.0 + {parameters.Expression(OwnerField(ownerPath, "filter/hpf_ramp"), voice.Filter.HighPassRamp)} * {voiceAge} * 2.0){hpfEnvelope} + patch_mod_hpf + {hpfMod})";
        var bpf = $"clip01({parameters.Expression(OwnerField(ownerPath, "filter/bpf"), voice.Filter.BandPass)})";
        var notch = $"clip01({parameters.Expression(OwnerField(ownerPath, "filter/notch"), voice.Filter.Notch)})";
        var highPassOrder = Math.Clamp(voice.Filter.HighPassOrder, 1, 12);
        var hasExplicitQ = voice.Filter.LowPassQ > 0 || parameters.IsBound(OwnerField(ownerPath, "filter/lpf_q"));
        var hasResonance = voice.Filter.LowPassResonance > 0 || parameters.IsBound(OwnerField(ownerPath, "filter/resonance"));
        var resonance = parameters.Expression(OwnerField(ownerPath, "filter/resonance"), voice.Filter.LowPassResonance);
        var lowPassQ = parameters.Expression(OwnerField(ownerPath, "filter/lpf_q"), voice.Filter.LowPassQ);
        var lowPassOrder = Math.Clamp(voice.Filter.LowPassOrder, 1, 12);
        var lowpass = hasExplicitQ
            ? ResonantLowPassCascade($"max(20.0, {lpf} * 18000.0)", $"max(0.1, {lowPassQ})", lowPassOrder)
            : hasResonance
            ? $"fi.resonlp(max(20.0, {lpf} * 18000.0), 0.7 + clip01({resonance}) * 18.0, 1.0)"
            : $"fi.lowpass({lowPassOrder}, max(20.0, {lpf} * 18000.0))";
        var bandpass = BandPassCascade(
            $"max(20.0, {bpf} * 18000.0)",
            $"max(0.1, {parameters.Expression(OwnerField(ownerPath, "filter/bpf_q"), voice.Filter.BandPassQ)})",
            voice.Filter.BandPassOrder);
        var notchFilter = NotchCascade(
            $"max(20.0, {notch} * 18000.0)",
            $"max(1.0, (max(20.0, {notch} * 18000.0)) / max(0.1, {parameters.Expression(OwnerField(ownerPath, "filter/notch_q"), voice.Filter.NotchQ)}))",
            voice.Filter.NotchOrder);
        var bandPassStage = voice.Filter.BandPass > 0 || parameters.IsBound(OwnerField(ownerPath, "filter/bpf"))
            ? $" : {bandpass}"
            : "";
        var notchStage = voice.Filter.Notch > 0 || parameters.IsBound(OwnerField(ownerPath, "filter/notch"))
            ? $" : {notchFilter}"
            : "";

        source.AppendLine($"{name}_freq = {frequency};");
        source.AppendLine($"{name}_osc = {oscillator};");
        source.AppendLine($"{name}_colored = ({name}_osc * (1.0 - {noiseMix}) + no.noise * {noiseMix});");
        source.AppendLine($"{name}_driven = ma.tanh({name}_colored * (1.0 + {driveExpression} * 12.0)) / ma.tanh(1.0 + {driveExpression} * 12.0);");
        source.AppendLine($"{name}_folded = {name}_driven * (1.0 - {foldExpression}) + fold({name}_driven * (1.0 + {foldExpression} * 3.5)) * {foldExpression};");
        source.AppendLine($"{name}_filtered = {name}_folded : {lowpass} : fi.highpass({highPassOrder}, max(5.0, ({hpf}) * ({hpf}) * 7000.0)){bandPassStage}{notchStage};");
        if (voice.Phaser.OffsetSeconds != 0 || voice.Phaser.RampSecondsPerSecond != 0 ||
            parameters.IsBound(OwnerField(ownerPath, "phaser/offset")) ||
            parameters.IsBound(OwnerField(ownerPath, "phaser/ramp")))
        {
            var delay = $"min(2047.0, max(0.0, abs({parameters.Expression(OwnerField(ownerPath, "phaser/offset"), voice.Phaser.OffsetSeconds)} + {parameters.Expression(OwnerField(ownerPath, "phaser/ramp"), voice.Phaser.RampSecondsPerSecond)} * {voiceAge}) * ma.SR))";
            source.AppendLine($"{name}_phased = {name}_filtered + ({name}_filtered : de.fdelay(2048, {delay}));");
        }
        else
        {
            source.AppendLine($"{name}_phased = {name}_filtered;");
        }
        source.AppendLine($"{name}_formants = {FormantExpression(name, voice, ownerPath, parameters)};");
        source.AppendLine($"{name} = (({name}_phased * (1.0 - {formantMix}) + {name}_formants * {formantMix}) * {envelope}{tremolo} * max(0.0, 1.0 + patch_mod_gain + {gain}) * {parameters.Expression(OwnerField(ownerPath, "gain"), voice.Gain)});");
        source.AppendLine();
    }

    private static string ResonantLowPassCascade(string cutoff, string q, int order)
    {
        var stages = Math.Max(1, (order + 1) / 2);
        return string.Join(" : ", Enumerable.Repeat($"fi.resonlp({cutoff}, {q}, 1.0)", stages));
    }

    private static string BandPassCascade(string center, string q, int order)
    {
        var stages = Math.Max(1, (Math.Clamp(order, 1, 12) + 1) / 2);
        return string.Join(" : ", Enumerable.Repeat($"fi.resonbp({center}, {q}, 1.0)", stages));
    }

    private static string NotchCascade(string center, string width, int order)
    {
        var stages = Math.Max(1, (Math.Clamp(order, 1, 12) + 1) / 2);
        return string.Join(" : ", Enumerable.Repeat($"fi.notchw({width}, {center})", stages));
    }

    private static void EmitSpectralBank(
        StringBuilder source,
        SynthPatch patch,
        SpectralBank bank,
        int bankIndex,
        string name,
        ParameterMap parameters,
        List<string> warnings,
        FaustExportOptions options)
    {
        const int tableSize = 131072;
        var table = PadSynthWaveform.Generate(bank, tableSize);
        var frequency = parameters.Expression(OwnerField(SpectralPath(bankIndex), "note/frequency"), bank.Treatment.Note.FrequencyHz);
        var readFrequency = $"({F(PadSynthWaveform.SampleRate)} / {F(tableSize)} * ({frequency}) / {F(bank.RootFrequencyHz)})";
        source.AppendLine($"{name}_wave = waveform {{{string.Join(",", table.Select(F))}}};");
        source.AppendLine($"{name}_read_pos = os.phasor({tableSize}, {readFrequency});");
        source.AppendLine($"{name}_read_index = int({name}_read_pos);");
        source.AppendLine($"{name}_read_frac = {name}_read_pos - float({name}_read_index);");
        source.AppendLine($"{name}_read_next = ({name}_read_index + 1) % {tableSize};");
        source.AppendLine($"{name}_wavetable = ({name}_wave, {name}_read_index : rdtable) * (1 - {name}_read_frac) + ({name}_wave, {name}_read_next : rdtable) * {name}_read_frac;");
        EmitVoice(source, patch, bank.Treatment, SpectralPath(bankIndex), name, parameters, warnings, options, $"{name}_wavetable");
    }

    private static string NoteFrequencyExpression(StringBuilder source, Playback playback, Note note, string name, string fieldPath, ParameterMap parameters)
    {
        if (UsesHostPlayback(playback))
        {
            return "freq";
        }
        if (note.Source != NoteSource.Host)
        {
            return parameters.Expression(fieldPath, note.FrequencyHz);
        }

        var control = $"{name}_note_freq";
        source.AppendLine($"{control} = hslider(\"{Escape(fieldPath)}\", {F(note.FrequencyHz)}, 20, 20000, 0.01) : si.smoo;");
        return control;
    }

    private static string NoteGateExpression(StringBuilder source, Playback playback, Note note, string name, string fieldPath, ParameterMap parameters)
    {
        if (UsesHostPlayback(playback))
        {
            return "gate";
        }
        if (note.Source != NoteSource.Host)
        {
            return parameters.Expression(fieldPath, note.GateSeconds);
        }

        var control = $"{name}_note_gate";
        source.AppendLine($"{control} = button(\"{Escape(fieldPath)}\");");
        return control;
    }

    private static string EnvelopeExpression(Envelope envelope, string gate, bool hostGate, string age, Func<string, string> value)
    {
        var attack = value("env/attack");
        var decay = value("env/decay");
        var sustain = value("env/sustain_level");
        var release = value("env/release");
        return hostGate
            ? $"en.adsr({attack}, {decay}, {sustain}, {release}, {gate})"
            : $"oneshot_adsr_at({age}, {attack}, {decay}, {sustain}, {release}, {gate})";
    }

    private static string RateLevelEnvelopeExpression(RateLevelEnvelope envelope, string gate, string age = "age") =>
        envelope.StartLevel == 0
            ? $"rl4_env_at({age}, {F(envelope.Rate1Seconds)}, {F(envelope.Level1)}, {Curve(envelope.Curve1)}, {F(envelope.Rate2Seconds)}, {F(envelope.Level2)}, {Curve(envelope.Curve2)}, {F(envelope.Rate3Seconds)}, {F(envelope.Level3)}, {Curve(envelope.Curve3)}, {F(envelope.Rate4Seconds)}, {F(envelope.Level4)}, {Curve(envelope.Curve4)}, {gate})"
            : $"rl4_env_from_at({age}, {F(envelope.StartLevel)}, {F(envelope.Rate1Seconds)}, {F(envelope.Level1)}, {Curve(envelope.Curve1)}, {F(envelope.Rate2Seconds)}, {F(envelope.Level2)}, {Curve(envelope.Curve2)}, {F(envelope.Rate3Seconds)}, {F(envelope.Level3)}, {Curve(envelope.Curve3)}, {F(envelope.Rate4Seconds)}, {F(envelope.Level4)}, {Curve(envelope.Curve4)}, {gate})";

    private static string Curve(RateLevelCurve curve) =>
        curve == RateLevelCurve.Exponential ? "1" : "0";

    private static string OscillatorExpression(SynthPatch patch, Voice voice, string ownerPath, string frequency, string duty, string fmIndex, ParameterMap parameters)
    {
        var hasFmMod = patch.Controls.Any(control => control.Modulator.Target == ModTarget.FmIndex) ||
                       voice.Modulators.Any(modulator => modulator.Target == ModTarget.FmIndex) ||
                       parameters.IsBound(OwnerField(ownerPath, "fm/index")) ||
                       parameters.IsBound(OwnerField(ownerPath, "fm/decay"));
        var phaseMod = voice.Fm.Index > 0 || voice.Fm.IndexDecaySeconds > 0 || hasFmMod
            ? $" + sin(2.0 * ma.PI * os.phasor(1.0, {frequency} * max(0.0, {parameters.Expression(OwnerField(ownerPath, "fm/ratio"), Math.Max(voice.Fm.Ratio, 0))}))) * ({fmIndex}) / ma.PI"
            : "";
        var phase = $"wrap01(os.phasor(1.0, {frequency}) + {parameters.Expression(OwnerField(ownerPath, "osc/phase"), voice.Oscillator.Phase)}{phaseMod})";
        return voice.Oscillator.Waveform switch
        {
            Waveform.Sine => $"sin(2.0 * ma.PI * {phase})",
            Waveform.Square => $"select2({phase} < {duty}, -0.5, 0.5)",
            Waveform.Sawtooth => $"2.0 * {phase} - 1.0",
            Waveform.Triangle => $"1.0 - 4.0 * abs({phase} - 0.5)",
            Waveform.Noise => "no.noise",
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    private static string VocalNetworkExpression(
        StringBuilder source,
        SynthPatch patch,
        VocalNetwork network,
        string ownerPath,
        string name,
        string frequency,
        ParameterMap parameters,
        List<string> warnings,
        FaustExportOptions options)
    {
        var paths = patch.WaveguidePaths.ToDictionary(path => path.Name, StringComparer.OrdinalIgnoreCase);
        var areas = patch.AreaFunctions.ToDictionary(area => area.Name, StringComparer.OrdinalIgnoreCase);
        var sourcePorts = patch.SourcePorts.ToDictionary(port => port.Name, StringComparer.OrdinalIgnoreCase);
        var contacts = patch.ConstrictionContacts.ToDictionary(contact => contact.Name, StringComparer.OrdinalIgnoreCase);
        var branches = patch.BranchPorts.ToDictionary(branch => branch.Name, StringComparer.OrdinalIgnoreCase);
        var radiation = patch.RadiationLoads.ToDictionary(load => load.Name, StringComparer.OrdinalIgnoreCase);
        var keepAlive = new List<string>();
        var radiated = new List<string>();

        source.AppendLine($"{name}_primitive_drive = 1.0;");
        var members = new List<LadderPath>();
        foreach (var pathName in network.Paths)
        {
            if (!paths.TryGetValue(pathName, out var path))
            {
                warnings.Add($"{name}: vocal network `{network.Name}` references missing waveguide path `{pathName}`");
                continue;
            }
            if (!areas.TryGetValue(path.AreaFunction, out var area))
            {
                warnings.Add($"{name}: waveguide path `{path.Name}` references missing area function `{path.AreaFunction}`");
                continue;
            }

            var load = network.Radiation
                .Select(loadName => radiation.TryGetValue(loadName, out var candidate) && candidate.Path.Equals(path.Name, StringComparison.OrdinalIgnoreCase) ? candidate : null)
                .FirstOrDefault(candidate => candidate is not null);
            members.Add(new LadderPath(
                path,
                area,
                AreaFunctionIndex(patch, area),
                WaveguidePathIndex(patch, path),
                $"{name}_primitive_path_{SafeIdentifier(path.Name)}",
                LadderCells(path, area.Shape, options),
                load,
                load is null ? 0 : RadiationLoadIndex(patch, load)));
        }

        // Per-path drive: sources, contact release and branch exchange sum into the path input. A branch whose two paths
        // are both in this network is a ladder junction instead and exchanges no flow term.
        var memberNames = members.Select(member => member.Path.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var injections = new Dictionary<string, IReadOnlyList<LadderInjection>>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            var path = member.Path;
            var sourceTerms = network.Sources
                .Select(sourceName => sourcePorts.TryGetValue(sourceName, out var port) && port.Path.Equals(path.Name, StringComparison.OrdinalIgnoreCase)
                    ? PrimitiveSourceExpression(source, patch, name, port, frequency, parameters, options, keepAlive)
                    : null)
                .Where(term => term is not null)
                .Cast<string>()
                .ToList();
            var contactTerms = new List<string>();
            var pathInjections = new List<LadderInjection>();
            foreach (var contactName in network.Contacts)
            {
                if (!contacts.TryGetValue(contactName, out var contact) || !contact.Path.Equals(path.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var (released, burst) = PrimitiveContactExpression(source, patch, name, contact, parameters, options, keepAlive);
                // A contact that has a position control surface lets its burst go in at that place; one whose place is a fixed number
                // keeps the burst at the glottal end with the rest of the path input.
                var position = OwnerField($"/vocal/contacts/{ConstrictionContactIndex(patch, contact)}", "position");
                if (patch.ControlSurfaces.Any(surface => surface.FieldPath.Equals(position, StringComparison.OrdinalIgnoreCase)))
                {
                    contactTerms.Add(released);
                    pathInjections.Add(new LadderInjection(parameters.Expression(position, contact.Position), burst));
                }
                else contactTerms.Add($"({released} + {burst})");
            }

            injections[path.Name] = pathInjections;
            var branchTerms = network.Branches
                .Select(branchName => branches.TryGetValue(branchName, out var branch) && branch.FromPath.Equals(path.Name, StringComparison.OrdinalIgnoreCase) && !memberNames.Contains(branch.ToPath)
                    ? PrimitiveBranchExpression(source, patch, name, branch, parameters, options, keepAlive)
                    : null)
                .Where(term => term is not null)
                .Cast<string>()
                .ToList();
            var pathInputs = sourceTerms.Concat(contactTerms).Concat(branchTerms).ToList();
            var input = $"{member.Prefix}_input";
            source.AppendLine($"    {input} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/input_flow", pathInputs.Count == 0 ? "0.0" : string.Join(" + ", pathInputs), -4, 4)};");
            inputs[path.Name] = input;
            keepAlive.Add(input);
        }

        var admittances = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var branchName in network.Branches)
        {
            if (branches.TryGetValue(branchName, out var branch) && memberNames.Contains(branch.FromPath) && memberNames.Contains(branch.ToPath))
            {
                admittances[branch.Name] = PrimitiveBranchAdmittance(source, patch, name, branch, parameters, options, keepAlive);
            }
        }

        var (lips, glottalPressures) = members.Count == 0
            ? (new Dictionary<string, string>(), new Dictionary<string, string>())
            : EmitVocalLadder(source, patch, network, name, members, inputs, injections, admittances, parameters, warnings);

        foreach (var member in members)
        {
            var path = member.Path;
            var representativeArea = $"{member.Prefix}_area";
            var delay = $"{member.Prefix}_delay";
            var incoming = $"{member.Prefix}_incoming_wave";
            var wave = $"{member.Prefix}_wave";
            var energyIn = $"{member.Prefix}_energy_in";
            var energyOut = $"{member.Prefix}_energy_out";
            var passivity = $"{member.Prefix}_passivity_ratio";
            var meanArea = $"({string.Join(" + ", Enumerable.Range(0, member.Cells).Select(member.A))}) / {member.Cells}.0";
            source.AppendLine($"    {representativeArea} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/area", meanArea, 0, 8)};");
            source.AppendLine($"    {delay} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/delay", $"{member.Cells}.0", 0, member.Cells)};");
            source.AppendLine($"    {incoming} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/incoming_wave", inputs[path.Name], -4, 4)};");
            source.AppendLine($"    {wave} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/outgoing_wave", lips[path.Name], -4, 4)};");
            source.AppendLine($"    {energyIn} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/energy_in", $"{representativeArea} * pow({incoming}, 2.0)", 0, 8)};");
            source.AppendLine($"    {energyOut} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/energy_out", $"{representativeArea} * pow({wave}, 2.0)", 0, 8)};");
            source.AppendLine($"    {passivity} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/passivity_ratio", $"{energyOut} / max(0.000001, {energyIn})", 0, 2)};");
            keepAlive.Add(representativeArea);
            keepAlive.Add(delay);
            keepAlive.Add(incoming);
            keepAlive.Add(wave);
            keepAlive.Add(energyIn);
            keepAlive.Add(energyOut);
            keepAlive.Add(passivity);

            foreach (var loadName in network.Radiation)
            {
                if (radiation.TryGetValue(loadName, out var load) && load.Path.Equals(path.Name, StringComparison.OrdinalIgnoreCase))
                {
                    radiated.Add(PrimitiveRadiationExpression(source, patch, name, load, wave, parameters, options, keepAlive));
                }
            }

            if (glottalPressures.TryGetValue(path.Name, out var glottalPressure))
            {
                // Tract wall radiation: the pressure inside the tract, low-passed, leaves through the cheeks and neck whether or not the mouth
                // is open. It is the only sound a closed mouth makes (the voice bar of a voiced stop) and sits far under the mouth's output
                // in a vowel.
                var wall = $"{member.Prefix}_wall_radiation";
                source.AppendLine($"    {wall} = {ProbeSignal(options, $"/debug/{name}/path/{path.Name}/wall_radiation", $"(({glottalPressure}) : fi.highpass(2, {WallRadiationHighpassHz}) : fi.lowpass(2, {WallRadiationLowpassHz})) * {WallRadiationGain}", -4, 4)};");
                keepAlive.Add(wall);
                radiated.Add(wall);
            }
        }

        var output = radiated.Count == 0 ? "0.0" : string.Join(" + ", radiated);
        if (options.DebugProbeUi && keepAlive.Count > 0)
        {
            output = $"attach(({output}), {string.Join(" + ", keepAlive)})";
        }

        source.AppendLine($"{name}_primitive_radiated = {output};");
        return $"{name}_primitive_radiated";
    }

    private static string PrimitiveSourceExpression(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        SourcePort port,
        string frequency,
        ParameterMap parameters,
        FaustExportOptions options,
        List<string> keepAlive)
    {
        var index = SourcePortIndex(patch, port);
        var owner = $"/vocal/sources/{index}";
        var safe = SafeIdentifier(port.Name);
        var pressure = parameters.Expression(OwnerField(owner, "pressure"), port.Pressure);
        var tension = parameters.Expression(OwnerField(owner, "tension"), port.Tension);
        var opening = parameters.Expression(OwnerField(owner, "opening"), port.Opening);
        var impedance = parameters.Expression(OwnerField(owner, "impedance"), port.Impedance);
        var flowScale = parameters.Expression(OwnerField(owner, "flow_scale"), port.FlowScale);
        // f0 is the voice frequency times the source's ratio (the stress cue), smoothed over 10 ms so a step in the ratio is a glide.
        // Its own 10 ms smoother also starts at its input: from 0 it glided the source's pitch up from nothing at the start of every word
        // (the control feeding it used to hide that under its own 100 ms climb) and rounded to a value up to ~4e-5 off its input.
        var pitchRatio = $"smoo_from(ba.tau2pole(0.01), {parameters.Expression(OwnerField(owner, "pitch_ratio"), port.PitchRatio)})";
        var load = $"{voiceName}_primitive_source_{safe}_load_pressure";
        var voiced = $"{voiceName}_primitive_source_{safe}_voiced";
        var flow = $"{voiceName}_primitive_source_{safe}_flow";
        source.AppendLine($"    {load} = {ProbeSignal(options, $"/debug/{voiceName}/source/{port.Name}/load_pressure", $"({impedance}) * ({pressure})", 0, 2)};");
        // Harmonic glottal source: a band-limited saw through a one-pole lowpass. Tilt 0 is the brightest source and 1 the
        // steepest rolloff; the cutoff sweeps five octaves, 6400 Hz down to 200 Hz, and sits below Nyquist.
        var cutoff = $"min(0.45 * ma.SR, 200.0 * pow(2.0, (1.0 - clip01({parameters.Expression(OwnerField(owner, "tilt"), port.Tilt)})) * 5.0))";
        var wave = port.Pulse == GlottalPulse.Rosenberg ? RosenbergPulse($"(({frequency}) * {pitchRatio})") : $"os.sawtooth(({frequency}) * {pitchRatio})";
        source.AppendLine($"    {voiced} = ({wave} : fi.lowpass(1, {cutoff})) * clip01({opening}) * clip01(0.25 + {tension});");
        source.AppendLine($"    {flow} = {ProbeSignal(options, $"/debug/{voiceName}/source/{port.Name}/flow", $"({flowScale}) * (({voiced}) * ma.tanh((({pressure}) * (0.5 + {tension})) / max(0.05, {impedance})) + 0.08 * {(port.NoiseHighPassHz > 0 ? $"(no.noise : fi.highpass(2, {port.NoiseHighPassHz.ToString("0.###", CultureInfo.InvariantCulture)}))" : "no.noise")} * {parameters.Expression(OwnerField(owner, "noise"), port.Noise)})", -2, 2)};");
        keepAlive.Add(load);
        keepAlive.Add(voiced);
        keepAlive.Add(flow);
        return flow;
    }

    // Rosenberg C flow pulse of one period (phase p of 0..1): opening 0.5 (1 - cos(pi p / 0.4)) for p < 0.4, return cos(pi/2 (p - 0.4) / 0.16)
    // for the next 0.16, closed after. Its mean is 0.4 / 2 + 0.16 * 2 / pi = 0.301859 and its rms about that mean is 0.372667; it is made zero-mean
    // and scaled by 0.57735 / 0.372667 = 1.549 to the rms of os.sawtooth (1 / sqrt 3), so a swap of the pulse leaves the SOURCE level where it was (the rendered level moves: the pulse has no strong upper harmonics for the tract to pass).
    public static string RosenbergPulse(string frequency) =>
        $"(((os.lf_sawpos({frequency}) : (\\(p).(select2(p < 0.4, select2(p < 0.56, 0.0, cos(ma.PI * 0.5 * (p - 0.4) / 0.16)), 0.5 * (1.0 - cos(ma.PI * p / 0.4)))))) - 0.301859) * 1.549)";

    private static (string Released, string Burst) PrimitiveContactExpression(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        ConstrictionContact contact,
        ParameterMap parameters,
        FaustExportOptions options,
        List<string> keepAlive)
    {
        var index = ConstrictionContactIndex(patch, contact);
        var owner = $"/vocal/contacts/{index}";
        var safe = SafeIdentifier(contact.Name);
        var opening = $"clip01({parameters.Expression(OwnerField(owner, "opening"), contact.Opening)})";
        var resistance = parameters.Expression(OwnerField(owner, "resistance"), contact.Resistance);
        var stored = parameters.Expression(OwnerField(owner, "stored_pressure"), contact.StoredPressure);
        var releaseGain = parameters.Expression(OwnerField(owner, "release_flow"), contact.ReleaseFlow);
        var released = $"{voiceName}_primitive_contact_{safe}_released_flow";
        var reservoir = $"{voiceName}_primitive_contact_{safe}_reservoir";
        var burst = $"{voiceName}_primitive_contact_{safe}_burst";
        source.AppendLine($"    {reservoir} = {ProbeSignal(options, $"/debug/{voiceName}/contact/{contact.Name}/reservoir", $"(({stored}) + (1.0 - {opening}) * {resistance})", 0, 2)};");
        source.AppendLine($"    {released} = {ProbeSignal(options, $"/debug/{voiceName}/contact/{contact.Name}/released_flow", $"({reservoir}) * {opening} * (1.0 - min(0.95, {resistance} * 0.5))", -2, 2)};");
        // Release burst: noise whose amplitude is the stored pressure through the opening area as it passes between shut and open
        // (4 * o * (1 - o) peaks at half open and vanishes at both ends), so a shut or fully open contact is silent.
        source.AppendLine($"    {burst} = {ProbeSignal(options, $"/debug/{voiceName}/contact/{contact.Name}/burst", $"no.noise * ({releaseGain}) * ({stored}) * 4.0 * {opening} * (1.0 - {opening})", -2, 2)};");
        keepAlive.Add(reservoir);
        keepAlive.Add(burst);
        keepAlive.Add(released);
        return (released, burst);
    }

    // Open fraction of a branch port: the ladder reads it as the velum area when the branch joins two paths of the network,
    // otherwise it scales the flow term PrimitiveBranchExpression exchanges.
    private static string PrimitiveBranchAdmittance(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        BranchPort branch,
        ParameterMap parameters,
        FaustExportOptions options,
        List<string> keepAlive)
    {
        var owner = $"/vocal/branches/{BranchPortIndex(patch, branch)}";
        var admittance = $"{voiceName}_primitive_branch_{SafeIdentifier(branch.Name)}_admittance";
        source.AppendLine($"    {admittance} = {ProbeSignal(options, $"/debug/{voiceName}/branch/{branch.Name}/admittance", $"clip01({parameters.Expression(OwnerField(owner, "opening"), branch.Opening)}) * clip01({parameters.Expression(OwnerField(owner, "coupling"), branch.Coupling)})", 0, 1)};");
        keepAlive.Add(admittance);
        return admittance;
    }

    private static string PrimitiveBranchExpression(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        BranchPort branch,
        ParameterMap parameters,
        FaustExportOptions options,
        List<string> keepAlive)
    {
        var admittance = PrimitiveBranchAdmittance(source, patch, voiceName, branch, parameters, options, keepAlive);
        var exchanged = $"{voiceName}_primitive_branch_{SafeIdentifier(branch.Name)}_exchanged_flow";
        source.AppendLine($"    {exchanged} = {ProbeSignal(options, $"/debug/{voiceName}/branch/{branch.Name}/exchanged_flow", $"0.0 - {admittance} * 0.05", -1, 1)};");
        keepAlive.Add(exchanged);
        return exchanged;
    }

    // DC and rumble block on the ladder's lip flow, below the lowest authored vowel F1 (about 270 Hz). It does not depend on the
    // aperture: the ladder's lip cell already carries the lip area, and a corner that rose with aperture (40 + 500 Hz) sat above
    // /u/'s F1 and put a 450 Hz hump in its envelope. The aperture stays the gain consonant closures use.
    private const string RadiationHighpassHz = "200.0";

    // Tract wall radiation (the voice bar). Corners: skin and soft tissue pass only the low end of the voice (below about 200-300 Hz), and
    // a second-order highpass at 90 Hz keeps the slow pressure drift of a shutting tract out (a 40 Hz first-order corner left it in). The gain
    // is a DESIGN VALUE set so a word-initial voiced closure reads 30 dB under the following vowel (/p/ 41 dB); the wall term moves a
    // vowel's f0 line by under 1 dB and its 200 and 300 Hz harmonics by up to 1.5 dB on one open vowel (no primary level retrieved;
    // docs/research/articulatory-vocal-tract-sources.md). Both corners are second-order sections: the closed-tract bar is about 25 dB down
    // above 300 Hz, not cut off there.
    private const string WallRadiationHighpassHz = "90.0";
    private const string WallRadiationLowpassHz = "300.0";
    private const string WallRadiationGain = "0.7";

    private static string PrimitiveRadiationExpression(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        RadiationLoad load,
        string wave,
        ParameterMap parameters,
        FaustExportOptions options,
        List<string> keepAlive)
    {
        var index = RadiationLoadIndex(patch, load);
        var owner = $"/vocal/radiation/{index}";
        var safe = SafeIdentifier(load.Name);
        var aperture = $"clip01({parameters.Expression(OwnerField(owner, "aperture"), load.Aperture)})";
        var impedance = parameters.Expression(OwnerField(owner, "impedance"), load.Impedance);
        var reflection = parameters.Expression(OwnerField(owner, "reflection"), load.Reflection);
        var boundary = $"{voiceName}_primitive_radiation_{safe}_boundary_flow";
        var flow = $"{voiceName}_primitive_radiation_{safe}_flow";
        var output = $"{voiceName}_primitive_radiation_{safe}_output";
        source.AppendLine($"    {voiceName}_primitive_radiation_{safe}_reflection = {ProbeSignal(options, $"/debug/{voiceName}/radiation/{load.Name}/reflection", reflection, -1, 1)};");
        source.AppendLine($"    {boundary} = {ProbeSignal(options, $"/debug/{voiceName}/radiation/{load.Name}/boundary_flow", $"({wave}) * {aperture} / max(0.05, {impedance})", -4, 4)};");
        source.AppendLine($"    {flow} = {ProbeSignal(options, $"/debug/{voiceName}/radiation/{load.Name}/flow", boundary, -4, 4)};");
        source.AppendLine($"    {output} = {ProbeSignal(options, $"/debug/{voiceName}/radiation/{load.Name}/output", $"{flow} : fi.highpass(1, {RadiationHighpassHz})", -4, 4)};");
        keepAlive.Add($"{voiceName}_primitive_radiation_{safe}_reflection");
        keepAlive.Add(boundary);
        keepAlive.Add(flow);
        keepAlive.Add(output);
        return output;
    }

    private static string AcousticNetworkExpression(
        StringBuilder source,
        SynthPatch patch,
        AcousticPortNetwork network,
        string ownerPath,
        string name,
        string frequency,
        ParameterMap parameters,
        List<string> warnings,
        FaustExportOptions options)
    {
        var paths = patch.AcousticPaths.ToDictionary(path => path.Name, StringComparer.OrdinalIgnoreCase);
        var sources = patch.AcousticSourcePorts.ToDictionary(port => port.Name, StringComparer.OrdinalIgnoreCase);
        var branches = patch.AcousticBranches.ToDictionary(branch => branch.Name, StringComparer.OrdinalIgnoreCase);
        var radiation = patch.AcousticRadiationPorts.ToDictionary(port => port.Name, StringComparer.OrdinalIgnoreCase);
        var terminals = patch.AcousticTerminals.ToDictionary(terminal => terminal.Name, StringComparer.OrdinalIgnoreCase);
        var connections = patch.AcousticConnections.ToDictionary(connection => connection.Name, StringComparer.OrdinalIgnoreCase);
        var waveClocks = patch.WaveClocks.ToDictionary(clock => clock.Name, StringComparer.OrdinalIgnoreCase);
        if (!paths.TryGetValue(network.PrimaryPath, out var primaryPath))
        {
            warnings.Add($"{name}: acoustic network `{network.Name}` has unknown primary path `{network.PrimaryPath}`");
            return "0.0";
        }

        if (network.Terminals.Count > 0)
        {
            var graph = AcousticGraphExpression(source, patch, network, name, frequency, parameters, warnings, paths, sources, radiation, terminals, connections, waveClocks, options);
            if (graph.Length > 0)
            {
                return graph;
            }
        }

        warnings.Add($"{name}: acoustic network `{network.Name}` has no valid graph terminals; graph audio is silent");
        return "0.0";
    }

    private static string MissingGraphTractExpression(StringBuilder source, List<string> warnings, string name)
    {
        warnings.Add($"{name}: vocal tract has no acoustic graph network; graph audio is silent");
        source.AppendLine($"{name}_acoustic_graph_radiated = 0.0;");
        return $"{name}_acoustic_graph_radiated";
    }

    private static string AcousticGraphExpression(
        StringBuilder source,
        SynthPatch patch,
        AcousticPortNetwork network,
        string name,
        string frequency,
        ParameterMap parameters,
        List<string> warnings,
        IReadOnlyDictionary<string, AcousticPath> paths,
        IReadOnlyDictionary<string, AcousticSourcePort> sources,
        IReadOnlyDictionary<string, AcousticRadiationPort> radiation,
        IReadOnlyDictionary<string, AcousticTerminal> terminals,
        IReadOnlyDictionary<string, AcousticConnection> connections,
        IReadOnlyDictionary<string, WaveClockPolicy> waveClocks,
        FaustExportOptions options)
    {
        var waveClock = ResolveWaveClock(network, waveClocks, warnings, name);
        var networkTerminals = new List<AcousticTerminal>();
        foreach (var terminalName in network.Terminals)
        {
            if (terminals.TryGetValue(terminalName, out var terminal))
            {
                networkTerminals.Add(terminal);
            }
            else
            {
                warnings.Add($"{name}: acoustic network `{network.Name}` has unknown terminal `{terminalName}`");
            }
        }
        if (networkTerminals.Count < 2)
        {
            warnings.Add($"{name}: acoustic graph `{network.Name}` needs at least two valid terminals; graph audio is silent");
            return "";
        }

        var terminalIndexes = networkTerminals
            .Select((terminal, index) => (terminal.Name, index))
            .ToDictionary(item => item.Name, item => item.index, StringComparer.OrdinalIgnoreCase);
        var terminalNodes = new Dictionary<string, AcousticGraphNode>(StringComparer.OrdinalIgnoreCase);
        var graphNodes = new List<AcousticGraphNode>();
        var segments = new List<AcousticGraphSegment>();
        foreach (var group in networkTerminals.GroupBy(terminal => terminal.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!paths.TryGetValue(group.Key, out var path))
            {
                warnings.Add($"{name}: acoustic graph `{network.Name}` terminal path `{group.Key}` is unknown");
                continue;
            }

            var groupTerminals = group.ToList();
            var topologyTerminals = groupTerminals
                .Where(terminal => terminal.Kind != AcousticTerminalKind.Source || terminal.Position <= 0.0001f || terminal.Position >= 0.9999f)
                .ToList();

            var ordered = topologyTerminals
                .GroupBy(terminal => MathF.Round(Math.Clamp(terminal.Position, 0, 1), 4))
                .OrderBy(positionGroup => positionGroup.Key)
                .ThenBy(positionGroup => positionGroup.Select(terminal => terminal.Name).Order(StringComparer.OrdinalIgnoreCase).First())
                .Select(positionGroup =>
                {
                    var nodeTerminals = positionGroup
                        .OrderBy(terminal => terminal.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var node = new AcousticGraphNode(
                        string.Join("_", nodeTerminals.Select(terminal => SafeIdentifier(terminal.Name))),
                        group.Key,
                        positionGroup.Key,
                        nodeTerminals);
                    graphNodes.Add(node);
                    foreach (var terminal in nodeTerminals)
                    {
                        terminalNodes[terminal.Name] = node;
                    }
                    return node;
                })
                .ToList();

            foreach (var terminal in groupTerminals.Except(topologyTerminals))
            {
                var nearest = ordered
                    .OrderBy(node => MathF.Abs(node.Position - Math.Clamp(terminal.Position, 0, 1)))
                    .ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (nearest is not null)
                {
                    ((List<AcousticTerminal>)nearest.Terminals).Add(terminal);
                    terminalNodes[terminal.Name] = nearest;
                }
            }

            for (var i = 0; i < ordered.Count - 1; i++)
            {
                if (Math.Abs(ordered[i + 1].Position - ordered[i].Position) < 0.0001f)
                {
                    continue;
                }

                segments.Add(new AcousticGraphSegment(
                    segments.Count,
                    path,
                    ordered[i],
                    ordered[i + 1],
                    ordered[i].Position,
                    ordered[i + 1].Position));
            }
        }

        if (segments.Count == 0)
        {
            warnings.Add($"{name}: acoustic graph `{network.Name}` produced no path segments; graph audio is silent");
            return "";
        }

        var incident = graphNodes.ToDictionary(node => node.Name, _ => new List<AcousticGraphPort>(), StringComparer.OrdinalIgnoreCase);
        foreach (var segment in segments)
        {
            incident[segment.Start.Name].Add(new AcousticGraphPort(segment, true));
            incident[segment.End.Name].Add(new AcousticGraphPort(segment, false));
        }

        var terminalConnection = new Dictionary<string, AcousticConnection>(StringComparer.OrdinalIgnoreCase);
        var nodeConnection = new Dictionary<string, AcousticConnection>(StringComparer.OrdinalIgnoreCase);
        foreach (var connectionName in network.Connections)
        {
            if (!connections.TryGetValue(connectionName, out var connection))
            {
                warnings.Add($"{name}: acoustic network `{network.Name}` has unknown connection `{connectionName}`");
                continue;
            }
            foreach (var terminalName in connection.Terminals)
            {
                if (terminalIndexes.ContainsKey(terminalName))
                {
                    terminalConnection[terminalName] = connection;
                    if (terminalNodes.TryGetValue(terminalName, out var node))
                    {
                        nodeConnection[node.Name] = connection;
                    }
                }
            }
        }

        source.AppendLine($"{name}_graph_drive = 1.0;");
        foreach (var terminal in networkTerminals)
        {
            var terminalIndex = AcousticTerminalIndex(patch, terminal);
            var terminalPath = $"/acoustic/terminals/{terminalIndex}";
            source.AppendLine($"{name}_graph_terminal_area_{SafeIdentifier(terminal.Name)} = max(0.000001, {TerminalAreaExpression(patch, paths, parameters, terminal)} * max(0.0, {parameters.Expression(OwnerField(terminalPath, "area_scale"), terminal.AreaScale)}));");
            var reflection = parameters.Expression(OwnerField(terminalPath, "reflection"), terminal.Reflection);
            if (terminal.Kind == AcousticTerminalKind.Radiation &&
                radiation.TryGetValue(terminal.Port.Length == 0 ? terminal.Name : terminal.Port, out var terminalRadiation))
            {
                reflection = RadiationBoundaryReflectionExpression(patch, parameters, terminalRadiation, reflection);
            }

            source.AppendLine($"{name}_graph_terminal_reflection_{SafeIdentifier(terminal.Name)} = {reflection};");
        }
        foreach (var node in graphNodes)
        {
            var areaTerminals = node.Terminals.Where(terminal => terminal.Kind != AcousticTerminalKind.Source).ToList();
            if (areaTerminals.Count == 0)
            {
                areaTerminals = node.Terminals.ToList();
            }
            source.AppendLine($"{name}_graph_node_area_{node.Name} = max(0.000001, {string.Join(" + ", areaTerminals.Select(terminal => $"{name}_graph_terminal_area_{SafeIdentifier(terminal.Name)}"))});");
            source.AppendLine($"{name}_graph_node_reflection_{node.Name} = ({string.Join(" + ", areaTerminals.Select(terminal => $"{name}_graph_terminal_reflection_{SafeIdentifier(terminal.Name)}"))}) / {F(Math.Max(1, areaTerminals.Count))};");
        }
        foreach (var segment in segments)
        {
            source.AppendLine($"{name}_graph_segment_area_{segment.Index} = max(0.000001, {SegmentAreaExpression(patch, parameters, segment)});");
        }

        foreach (var connectionName in network.Connections)
        {
            if (!connections.TryGetValue(connectionName, out var connection))
            {
                continue;
            }
            var connectionIndex = AcousticConnectionIndex(patch, connection);
            var connectionPath = $"/acoustic/connections/{connectionIndex}";
            source.AppendLine($"{name}_graph_connection_coupling_{SafeIdentifier(connection.Name)} = clip01({parameters.Expression(OwnerField(connectionPath, "coupling"), connection.Coupling)});");
            source.AppendLine($"{name}_graph_connection_loss_{SafeIdentifier(connection.Name)} = clip01({parameters.Expression(OwnerField(connectionPath, "loss"), connection.Loss)});");
        }
        source.AppendLine($"{name}_graph_radiation_gain = 1.0;");

        foreach (var sourceName in network.SourcePorts)
        {
            if (sources.TryGetValue(sourceName, out var port))
            {
                var sourceExpression = IsTissueValveSource(port)
                    ? "0.0"
                    : AcousticSourceExpression(patch, port, frequency, parameters);
                source.AppendLine($"{name}_graph_source_{SafeIdentifier(sourceName)} = {sourceExpression};");
            }
        }

        var stateCount = segments.Count * 2;
        var stateInputs = segments.Select(segment => $"r{segment.Index}")
            .Concat(segments.Select(segment => $"l{segment.Index}"))
            .ToList();
        var nextStates = new List<string>(stateCount);
        var debugProbeKeepAlive = new List<string>();
        source.AppendLine($"{name}_graph(x) = {name}_graph_loop ~ si.bus({stateCount}) : (si.block({stateCount}), _) with {{");
        source.AppendLine($"  {name}_graph_loop({string.Join(", ", stateInputs)}) = {string.Join(", ", NextStatesPlaceholder(stateCount))}, {name}_graph_out with {{");

        foreach (var segment in segments)
        {
            source.AppendLine($"    {name}_graph_in_{segment.Index}_start = l{segment.Index};");
            source.AppendLine($"    {name}_graph_in_{segment.Index}_end = r{segment.Index};");
        }
        foreach (var node in graphNodes)
        {
            var ports = incident[node.Name];
            var incidentPressure = ports.Count == 0
                ? "0.0"
                : $"({string.Join(" + ", ports.Select(port => GraphIncoming(name, port)))}) / {F(ports.Count)}";
            var incidentName = $"{name}_graph_node_incident_pressure_{node.Name}";
            var nodeSourceName = NodeSourceIdentifier(name, node);
            var nodeSourceExpression = EmitNodeSourceExpression(source, patch, name, node, incident[node.Name], sources, frequency, parameters, options);
            source.AppendLine($"    {incidentName} = {ProbeSignal(options, $"/debug/{name}/node/{node.Name}/incident_pressure", incidentPressure, -2, 2)};");
            source.AppendLine($"    {nodeSourceName} = {ProbeSignal(options, $"/debug/{name}/node/{node.Name}/source", nodeSourceExpression, -2, 2)};");
            debugProbeKeepAlive.Add(incidentName);
            debugProbeKeepAlive.Add(nodeSourceName);
        }

        var connectionGroups = network.Connections
            .Select(connectionName => connections.TryGetValue(connectionName, out var connection) ? connection : null)
            .Where(connection => connection is not null)
            .Cast<AcousticConnection>()
            .ToList();
        foreach (var connection in connectionGroups)
        {
            var ports = connection.Terminals
                .Where(terminalNodes.ContainsKey)
                .Select(terminalName => networkTerminals.First(terminal => terminal.Name.Equals(terminalName, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(terminal =>
                {
                    var node = terminalNodes[terminal.Name];
                    return incident[node.Name].Select(port => (node, terminal, port, nodePortCount: incident[node.Name].Count));
                })
                .ToList();
            if (ports.Count < 2)
            {
                continue;
            }

            var safeConnection = SafeIdentifier(connection.Name);
            EmitConnectionScatter(source, name, connection, safeConnection, ports, options, debugProbeKeepAlive);
        }

        var radiated = new List<string>();
        foreach (var node in graphNodes)
        {
            var ports = incident[node.Name];
            if (ports.Count == 0)
            {
                continue;
            }
            if (nodeConnection.ContainsKey(node.Name))
            {
                continue;
            }

            var sourceInjection = NodeSourceIdentifier(name, node);
            var reflection = $"{name}_graph_node_reflection_{node.Name}";
            if (TryEmitRadiationBoundaryScatter(source, patch, name, node, ports, sourceInjection, radiation, parameters, options, debugProbeKeepAlive))
            {
                // Emitted as a radiation boundary load, so reflected energy is
                // shaped before it re-enters the graph.
            }
            else if (TryEmitTwoPortPathScatter(source, name, node, ports, sourceInjection, options, debugProbeKeepAlive))
            {
                // Emitted as a local area-discontinuity junction.
            }
            else if (ports.Count > 1)
            {
                EmitUnconnectedNodeAreaScatter(source, name, node, ports, sourceInjection, options, debugProbeKeepAlive);
            }
            else foreach (var port in ports)
            {
                var outgoing = GraphOutgoing(name, port);
                var incoming = GraphIncoming(name, port);
                source.AppendLine($"    {outgoing} = {incoming} * {reflection} + ({sourceInjection}) / {F(Math.Max(1, ports.Count))};");
            }

            foreach (var terminal in node.Terminals.Where(terminal => terminal.Kind == AcousticTerminalKind.Radiation && radiation.ContainsKey(terminal.Port.Length == 0 ? terminal.Name : terminal.Port)))
            {
                var radiationPort = radiation[terminal.Port.Length == 0 ? terminal.Name : terminal.Port];
                var radiationIndex = AcousticRadiationPortIndex(patch, radiationPort);
                var radiationPath = $"/acoustic/radiation/{radiationIndex}";
                var opening = RadiationApertureExpression(patch, parameters, radiationPort);
                var loss = $"clip01({parameters.Expression(OwnerField(radiationPath, "loss"), radiationPort.Loss)})";
                var safeTerminal = SafeIdentifier(terminal.Name);
                var terminalArea = $"{name}_graph_terminal_area_{safeTerminal}";
                var referenceArea = $"{name}_graph_radiation_reference_area_{safeTerminal}";
                var differentiation = $"{name}_graph_radiation_differentiation_{safeTerminal}";
                var highpass = $"{name}_graph_radiation_highpass_{safeTerminal}";
                var admittance = $"{name}_graph_radiation_admittance_{safeTerminal}";
                var flow = $"({string.Join(" + ", ports.Select(port => $"({GraphIncoming(name, port)} - {GraphOutgoing(name, port)})"))})";
                var flowName = $"{name}_graph_radiation_flow_{safeTerminal}";
                source.AppendLine($"    {name}_graph_radiation_model_{safeTerminal} = {F((int)EffectiveRadiationModel(radiationPort))};");
                source.AppendLine($"    {referenceArea} = {RadiationReferenceAreaExpression(radiationPort, opening)};");
                source.AppendLine($"    {differentiation} = {RadiationDifferentiationExpression(radiationPort, opening)};");
                source.AppendLine($"    {highpass} = {RadiationHighpassExpression(radiationPort, opening, true)};");
                source.AppendLine($"    {admittance} = {ProbeSignal(options, $"/debug/{name}/radiation/{terminal.Name}/admittance", $"sqrt(clip01(({terminalArea}) / max(0.000001, ({terminalArea}) + ({referenceArea}))))", 0, 1)};");
                source.AppendLine($"    {flowName} = {ProbeSignal(options, $"/debug/{name}/radiation/{terminal.Name}/flow", flow, -2, 2)};");
                radiated.Add($"(({flowName} * (1.0 - ({differentiation})) + ({flowName} : fi.highpass(1, {highpass})) * ({differentiation})) * {loss} * {admittance})");
            }
        }

        foreach (var segment in segments)
        {
            var delayExpression = SegmentDelayExpression(segment);
            var maxDelay = SegmentMaxDelay(segment, waveClock);
            source.AppendLine($"    {name}_graph_delay_{segment.Index} = {delayExpression};");
            source.AppendLine($"    {name}_graph_segment_loss_{segment.Index} = {SegmentLossExpression(name, segment)};");
            source.AppendLine($"    {name}_graph_next_r{segment.Index} = {GraphOutgoing(name, new AcousticGraphPort(segment, true))} : {WaveClockDelayExpression(waveClock, maxDelay, $"{name}_graph_delay_{segment.Index}")} * {name}_graph_segment_loss_{segment.Index};");
            source.AppendLine($"    {name}_graph_next_l{segment.Index} = {GraphOutgoing(name, new AcousticGraphPort(segment, false))} : {WaveClockDelayExpression(waveClock, maxDelay, $"{name}_graph_delay_{segment.Index}")} * {name}_graph_segment_loss_{segment.Index};");
            nextStates.Add($"{name}_graph_next_r{segment.Index}");
        }
        nextStates.AddRange(segments.Select(segment => $"{name}_graph_next_l{segment.Index}"));
        source.Replace(string.Join(", ", NextStatesPlaceholder(stateCount)), string.Join(", ", nextStates));
        var graphOutput = $"({(radiated.Count == 0 ? "0.0" : string.Join(" + ", radiated))}) * {name}_graph_radiation_gain";
        if (options.DebugProbeUi && debugProbeKeepAlive.Count > 0)
        {
            graphOutput = $"attach(({graphOutput}), {string.Join(" + ", debugProbeKeepAlive)})";
        }
        source.AppendLine($"    {name}_graph_out = {graphOutput};");
        source.AppendLine("  };");
        source.AppendLine("};");
        source.AppendLine($"{name}_acoustic_graph_radiated = {name}_graph({name}_graph_drive);");
        return $"{name}_acoustic_graph_radiated";
    }

    private static string RadiationApertureExpression(
        SynthPatch patch,
        ParameterMap parameters,
        AcousticRadiationPort radiationPort)
    {
        var radiationIndex = AcousticRadiationPortIndex(patch, radiationPort);
        var radiationPath = $"/acoustic/radiation/{radiationIndex}";
        var rawOpening = $"max(0.0, {parameters.Expression(OwnerField(radiationPath, "opening"), radiationPort.Opening)})";
        return radiationPort.Kind is AcousticRadiationKind.Lip or AcousticRadiationKind.Beak
            ? $"pow(clip01(({rawOpening}) / 1.5), 2.0)"
            : rawOpening;
    }

    private static string RadiationBoundaryReflectionExpression(
        SynthPatch patch,
        ParameterMap parameters,
        AcousticRadiationPort radiationPort,
        string openReflection)
    {
        var aperture = RadiationApertureExpression(patch, parameters, radiationPort);
        var closedReflection = radiationPort.Kind is AcousticRadiationKind.Lip or AcousticRadiationKind.Beak
            ? "0.96"
            : "0.72";
        return $"(({closedReflection}) * (1.0 - clip01({aperture})) + ({openReflection}) * clip01({aperture}))";
    }

    private static AcousticRadiationModel EffectiveRadiationModel(AcousticRadiationPort port) =>
        port.Model != AcousticRadiationModel.SimpleReflection
            ? port.Model
            : port.Kind switch
            {
                AcousticRadiationKind.Beak => AcousticRadiationModel.Beak,
                AcousticRadiationKind.Nostril => AcousticRadiationModel.Nostril,
                AcousticRadiationKind.Membrane or AcousticRadiationKind.Vent => AcousticRadiationModel.Wall,
                _ => AcousticRadiationModel.SimpleReflection
            };

    private static string RadiationReferenceAreaExpression(AcousticRadiationPort port, string aperture) => EffectiveRadiationModel(port) switch
    {
        AcousticRadiationModel.LipPiston => $"max(0.18, 1.90 * 1.90 * (0.30 + 0.70 * clip01({aperture})))",
        AcousticRadiationModel.Beak => $"max(0.10, 1.10 * 1.10 * (0.25 + 0.75 * clip01({aperture})))",
        AcousticRadiationModel.Nostril => $"max(0.08, 0.70 * 0.70 * (0.50 + 0.50 * clip01({aperture})))",
        AcousticRadiationModel.Wall => "0.35",
        _ => "1.0"
    };

    private static string RadiationDifferentiationExpression(AcousticRadiationPort port, string aperture) => EffectiveRadiationModel(port) switch
    {
        AcousticRadiationModel.LipPiston => $"(0.62 + 0.24 * clip01({aperture}))",
        AcousticRadiationModel.Beak => $"(0.50 + 0.22 * clip01({aperture}))",
        AcousticRadiationModel.Nostril => $"(0.45 + 0.20 * clip01({aperture}))",
        AcousticRadiationModel.Wall => "0.18",
        _ => "0.50"
    };

    private static string RadiationHighpassExpression(AcousticRadiationPort port, string aperture, bool graph) => EffectiveRadiationModel(port) switch
    {
        AcousticRadiationModel.LipPiston => graph
            ? $"(120.0 + 180.0 * clip01({aperture}))"
            : $"(60.0 + 50.0 * clip01({aperture}))",
        AcousticRadiationModel.Beak => graph
            ? $"(180.0 + 220.0 * clip01({aperture}))"
            : $"(90.0 + 90.0 * clip01({aperture}))",
        AcousticRadiationModel.Nostril => graph
            ? $"(55.0 + 75.0 * clip01({aperture}))"
            : $"(30.0 + 30.0 * clip01({aperture}))",
        AcousticRadiationModel.Wall => "15.0",
        _ => "20.0"
    };

    private static string AcousticSourceExpression(
        SynthPatch patch,
        AcousticSourcePort port,
        string frequency,
        ParameterMap parameters,
        string? localPressure = null)
    {
        var index = AcousticSourcePortIndex(patch, port);
        var path = $"/acoustic/sources/{index}";
        var pressure = $"clip01({parameters.Expression(OwnerField(path, "pressure"), port.Pressure)})";
        var tension = $"clip01({parameters.Expression(OwnerField(path, "tension"), port.Tension)})";
        var opening = $"max(0.0, {parameters.Expression(OwnerField(path, "opening"), port.Opening)})";
        var noise = $"clip01({parameters.Expression(OwnerField(path, "noise"), port.Noise)})";
        var transient = $"clip01({parameters.Expression(OwnerField(path, "transient"), port.Transient)})";
        var balance = $"({parameters.Expression(OwnerField(path, "balance"), port.Balance)}) * ({SourcePositionWeightExpression(port, path, parameters)})";
        var impedance = $"max(0.0, {parameters.Expression(OwnerField(path, "impedance"), port.Impedance)})";
        var mass = $"max(0.02, {parameters.Expression(OwnerField(path, "mass"), port.Mass)})";
        var damping = $"max(0.0, {parameters.Expression(OwnerField(path, "damping"), port.Damping)})";
        var stiffness = $"max(0.0, {parameters.Expression(OwnerField(path, "stiffness"), port.Stiffness)})";
        var saturation = $"max(0.0, {parameters.Expression(OwnerField(path, "saturation"), port.Saturation)})";
        var flowScale = $"max(0.0, {parameters.Expression(OwnerField(path, "flow_scale"), port.FlowScale * MathF.Max(0, port.Drive))})";
        var tissueLoss = $"clip01({parameters.Expression(OwnerField(path, "tissue_loss"), port.TissueLoss)})";
        var apertureShape = $"clip01({parameters.Expression(OwnerField(path, "aperture_shape"), port.ApertureShape)})";
        var flowLoss = $"max(0.0, {parameters.Expression(OwnerField(path, "flow_loss"), port.FlowLoss)})";
        var loadCoupling = $"max(0.0, {parameters.Expression(OwnerField(path, "load_coupling"), port.LoadCoupling)})";
        var restOpening = $"max(0.0, {parameters.Expression(OwnerField(path, "rest_opening"), port.RestOpening)})";
        var effectivePressure = localPressure is null
            ? pressure
            : $"clip01(({pressure}) - 0.14 * ({impedance}) * ({localPressure}))";
        var load = localPressure is null
            ? "1.0"
            : $"(1.0 / (1.0 + 0.25 * ({impedance}) * abs({localPressure})))";
        var detune = port.Kind == AcousticSourceKind.Labial ? $" * (1.0 + ({balance} - 0.5) * 0.018)" : "";
        var phase = $"os.phasor(1.0, {frequency}{detune})";
        var closure = $"clip01((0.12 - ({opening})) / 0.12)";
        var release = $"(max(0.0, (({closure}) : mem) - ({closure})) : + ~ *(0.995))";
        var releasePressure = localPressure is null
            ? "1.0"
            : $"(0.20 + 2.80 * clip01((abs({localPressure}) * ({closure})) : + ~ *(0.992)))";
        var pressureDrive = localPressure is null
            ? "1.0"
            : $"(0.50 + 1.50 * clip01(abs({localPressure})))";
        var turbulence = $"(no.noise : fi.highpass(2, 900.0 + 2600.0 * clip01(1.0 - {opening})))";
        var apertureNoiseGate = $"min(clip01((0.85 - {opening}) / 0.85), clip01(25.0 * ({opening} - 0.04)))";
        var releaseBurstGate = $"clip01({opening} / 0.8) * {release}";
        if (IsTissueValveSource(port))
        {
            return TissueValveInlineExpression(frequency, pressure, tension, opening, noise, balance, mass, damping, stiffness, saturation, flowScale, tissueLoss, apertureShape, flowLoss, loadCoupling, restOpening, localPressure);
        }

        return port.Kind switch
        {
            AcousticSourceKind.Glottal =>
                $"{GlottalSourceExpression(phase, tension, opening, effectivePressure, noise, balance)} * {load}",
            AcousticSourceKind.Labial =>
                $"(ma.tanh((sin(2.0 * ma.PI * {phase}) - {tension} * 0.35 * sin(4.0 * ma.PI * {phase})) * (2.0 + 8.0 * {effectivePressure})) * {effectivePressure} * {opening} + no.noise * {noise} * {effectivePressure} * (1.0 - {tension})) * {balance} * {load}",
            AcousticSourceKind.Reed =>
                $"(ma.tanh(sin(2.0 * ma.PI * {phase}) * (1.0 + {effectivePressure} * 8.0)) * {opening} + no.noise * {noise} * 0.2) * {balance} * {load}",
            AcousticSourceKind.TurbulenceJet =>
                $"(({turbulence}) * {noise} * {effectivePressure} * ({pressureDrive}) * ({apertureNoiseGate}) * 0.62 + ({turbulence}) * {noise} * {transient} * ({pressureDrive}) * ({releaseBurstGate}) * 1.2 + {transient} * {effectivePressure} * {release} * {releasePressure} * 0.58 * (0.8 + 0.8 * clip01({opening} / 0.8))) * {balance} * {load}",
            AcousticSourceKind.Click =>
                $"no.noise * {effectivePressure} * max({opening}, {transient}) * exp(0.0 - age * 120.0) * {balance} * {load}",
            AcousticSourceKind.Synthetic =>
                $"sin(2.0 * ma.PI * {phase}) * {effectivePressure} * {opening} * {balance} * {load}",
            _ => "0.0"
        };
    }

    private static bool IsTissueValveSource(AcousticSourcePort port) =>
        port.Model == AcousticSourceModel.TissueValve ||
        port.Model == AcousticSourceModel.Default && port.Kind is AcousticSourceKind.Labial or AcousticSourceKind.Glottal;

    private static string TissueValveInlineExpression(
        string frequency,
        string pressure,
        string tension,
        string opening,
        string noise,
        string balance,
        string mass,
        string damping,
        string stiffness,
        string saturation,
        string flowScale,
        string tissueLoss,
        string apertureShape,
        string flowLoss,
        string loadCoupling,
        string restOpening,
        string? localPressure)
    {
        var loadPressure = localPressure ?? "0.0";
        var stiffnessHint = $"max(0.00002, min(0.16, pow(2.0 * ma.PI * max(20.0, {frequency}) / ma.SR, 2.0)))";
        var effectiveStiffness = $"max(({stiffness}), ({stiffnessHint}) * (0.35 + 1.65 * ({tension})))";
        var pressureDrive = $"max(0.0, ({pressure}) - ({loadCoupling}) * ma.tanh({loadPressure}))";
        var velocityDecay = $"min(0.9995, max(0.20, 1.0 - ((0.008 + 0.08 * ({damping}) + 0.055 * ({tissueLoss})) / ({mass}))))";
        var displacementDecay = $"min(0.9998, max(0.20, 1.0 - 0.0008 / ({mass})))";
        var velocity = $"((({pressureDrive}) * (0.0004 + 0.0024 * (1.0 - clip01({opening}))) - ({loadCoupling}) * ({loadPressure}) * 0.001) : + ~ *(({velocityDecay}) / (1.0 + 10.0 * ({effectiveStiffness}) + 0.4 * ({saturation}))))";
        var displacement = $"(({velocity}) : + ~ *(({displacementDecay}) / (1.0 + 1.5 * ({effectiveStiffness}))))";
        var linearAperture = $"max(0.0, ({restOpening}) + ({opening}) + ({displacement}) - ({saturation}) * pow(({displacement}), 3.0))";
        var aperture = $"(({linearAperture}) * (1.0 - 0.55 * ({apertureShape})) + pow(({linearAperture}), 2.0) * (0.55 * ({apertureShape})))";
        var flowResistance = $"(1.0 + ({flowLoss}) * (0.35 + 1.8 / max(0.035, ({aperture}) + ({restOpening}))))";
        var turbulence = $"(no.noise : fi.highpass(2, 1200.0 + 2800.0 * clip01(1.0 - ({aperture}))))";
        return $"(ma.tanh((({pressureDrive}) * ({aperture}) * (1.5 + 3.5 * ({flowScale}))) / ({flowResistance})) * ({flowScale}) + ({turbulence}) * ({noise}) * ({pressureDrive}) * clip01({aperture}) * (1.0 - 0.55 * ({tension})) / ({flowResistance})) * ({balance})";
    }

    private static string GlottalSourceExpression(
        string phase,
        string tension,
        string opening,
        string pressure,
        string noise,
        string balance)
    {
        var legacy = LegacyGlottalExpression(phase, tension, opening);
        var brightness = $"(0.10 * (1.0 - 0.35 * ({tension})) * sin(6.0 * ma.PI * {phase}) + 0.05 * (1.0 - 0.50 * ({tension})) * sin(8.0 * ma.PI * {phase}))";
        var shaped = $"(({legacy}) + 1.4 * ({legacy}) * ({legacy}) * ({legacy}) + {brightness})";
        var normalized = $"ma.tanh(({shaped}) * 0.70)";
        return $"(({normalized}) * {pressure} * 0.72 + no.noise * {noise} * {pressure} * (1.0 - sqrt(max(0.0, {tension})))) * {balance}";
    }

    private static string LegacyGlottalExpression(string phase, string tension, string opening) =>
        $"(select2({phase} < (0.42 + clip01({opening}) * 0.36), -0.28 * sin(ma.PI * ({phase} - (0.42 + clip01({opening}) * 0.36)) / max(0.001, 1.0 - (0.42 + clip01({opening}) * 0.36))), sin(ma.PI * {phase} / max(0.001, 0.42 + clip01({opening}) * 0.36))) - (0.12 + {tension} * 0.62) * sin(4.0 * ma.PI * {phase}) + 0.18 * (sin(2.0 * ma.PI * {phase}) - {tension} * 0.35 * sin(4.0 * ma.PI * {phase}))) * (0.45 + 0.75 * pow(max(0.0, {tension}), 0.35))";

    private static string SourcePositionWeightExpression(
        AcousticSourcePort port,
        string path,
        ParameterMap parameters)
    {
        if (port.PositionControl is not { } control)
        {
            return "1.0";
        }

        var index = parameters.Expression(OwnerField(path, "position/index"), control.Index);
        var width = parameters.Expression(OwnerField(path, "position/width"), control.Width);
        var indexScale = parameters.Expression(OwnerField(path, "position/index_scale"), control.IndexScale);
        var target = $"clip01(({index}) * max(0.0, {indexScale}))";
        var radius = $"max(0.000001, ({width}) * max(0.0, {indexScale}))";
        var distance = $"abs({F(port.Position)} - ({target})) / ({radius})";
        return $"select2(({distance}) < 1.0, 0.0, 0.5 + 0.5 * cos(ma.PI * ({distance})))";
    }

    private static void EmitOperatorGraph(StringBuilder source, Playback playback, OperatorGraph graph, string name, ParameterMap parameters, List<string> warnings)
    {
        if (graph.Operators.Count == 0)
        {
            warnings.Add($"{name}: empty operator graph was ignored");
            source.AppendLine($"{name} = 0.0;");
            return;
        }

        var ordered = TopologicalOperators(graph, warnings, name);
        var operatorIds = graph.Operators.Select(op => op.Id).ToHashSet();
        var carrierIds = graph.Carriers.Where(operatorIds.Contains).ToList();
        if (carrierIds.Count == 0)
        {
            warnings.Add($"{name}: operator graph has no valid carriers");
            source.AppendLine($"{name} = 0.0;");
            return;
        }

        var graphIndex = GraphIndex(name);
        var graphPath = $"/opgraphs/{graphIndex}";
        var graphNoteFreq = UsesHostPlayback(playback)
            ? "freq"
            : graph.Note.Source == NoteSource.Host
            ? $"{name}_note_freq"
            : parameters.Expression($"{graphPath}/note/frequency", graph.Note.FrequencyHz);
        var graphNoteGate = UsesHostPlayback(playback)
            ? "gate"
            : graph.Note.Source == NoteSource.Host
            ? $"{name}_note_gate"
            : parameters.Expression($"{graphPath}/note/gate", graph.Note.GateSeconds);
        if (!UsesHostPlayback(playback) && graph.Note.Source == NoteSource.Host)
        {
            source.AppendLine($"{name}_note_freq = hslider(\"/{name}/note/frequency\", {F(graph.Note.FrequencyHz)}, 20, 20000, 0.01) : si.smoo;");
            source.AppendLine($"{name}_note_gate = button(\"/{name}/note/gate\");");
        }
        var graphVibratoDepth = parameters.Expression($"{graphPath}/pitch/vibrato", graph.VibratoDepth);
        var graphVibratoHz = parameters.Expression($"{graphPath}/pitch/vibrato_hz", graph.VibratoHz);
        var graphVibratoDelay = parameters.Expression($"{graphPath}/pitch/vibrato_delay", graph.VibratoDelaySeconds);
        var hasGraphVibrato = graph.VibratoDepth > 0 && graph.VibratoHz > 0 ||
                              parameters.IsBound($"{graphPath}/pitch/vibrato") ||
                              parameters.IsBound($"{graphPath}/pitch/vibrato_hz");
        var graphPitchMod = hasGraphVibrato
            ? $" * max(0.0, 1.0 + clip01(age / max(0.0001, {graphVibratoDelay})) * {graphVibratoDepth} * lfo_sin({graphVibratoHz}, 0.0))"
            : "";
        source.AppendLine($"{name}_freq = {graphNoteFreq}{graphPitchMod};");
        foreach (var op in ordered)
        {
            var opName = $"{name}_op_{op.Id}";
            var operatorPath = $"{graphPath}/operators/{op.Id}";
            var incoming = graph.Edges
                .Where(edge => edge.TargetId == op.Id && operatorIds.Contains(edge.SourceId))
                .Select(edge => $"{name}_op_{edge.SourceId} * {parameters.Expression($"{graphPath}/routes/{edge.SourceId}>{edge.TargetId}/index", edge.Index)}")
                .ToList();
            var externalPhaseMod = incoming.Count == 0 ? "0.0" : string.Join(" + ", incoming);
            var envelope = op.RateLevelEnvelope is not null
                ? RateLevelEnvelopeExpression(
                    op.RateLevelEnvelope,
                    UsesHostPlayback(playback) || op.Note.Source == NoteSource.Host ? graphNoteGate : F(op.Note.GateSeconds))
                : EnvelopeExpression(
                    op.Envelope,
                    UsesHostPlayback(playback) || op.Note.Source == NoteSource.Host ? graphNoteGate : F(op.Note.GateSeconds),
                    UsesHostPlayback(playback) || op.Note.Source == NoteSource.Host,
                    "age",
                    field => field switch
                    {
                        "env/attack" => parameters.Expression($"{operatorPath}/env/attack", op.Envelope.AttackSeconds),
                        "env/decay" => parameters.Expression($"{operatorPath}/env/decay", op.Envelope.DecaySeconds),
                        "env/sustain_level" => parameters.Expression($"{operatorPath}/env/sustain_level", op.Envelope.SustainLevel),
                        "env/release" => parameters.Expression($"{operatorPath}/env/release", op.Envelope.ReleaseSeconds),
                        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null)
                    });
            if (op.Feedback != 0)
            {
                var feedback = parameters.Expression($"{operatorPath}/feedback", op.Feedback);
                source.AppendLine($"{opName} = ((_ * {feedback} + ({externalPhaseMod})) : \\(pm).(sin(2.0 * ma.PI * (os.phasor(1.0, {name}_freq * max(0.0, {parameters.Expression($"{operatorPath}/ratio", op.Ratio)})) + pm / ma.PI)) * {envelope} * {parameters.Expression($"{operatorPath}/level", op.Level)})) ~ _;");
            }
            else
            {
                source.AppendLine($"{opName} = sin(2.0 * ma.PI * (os.phasor(1.0, {name}_freq * max(0.0, {parameters.Expression($"{operatorPath}/ratio", op.Ratio)})) + ({externalPhaseMod}) / ma.PI)) * {envelope} * {parameters.Expression($"{operatorPath}/level", op.Level)};");
            }
        }

        source.AppendLine($"{name} = ({string.Join(" + ", carrierIds.Select(id => $"{name}_op_{id}"))}) * {parameters.Expression($"{graphPath}/gain", graph.Gain)};");
        source.AppendLine();
    }

    private static IReadOnlyList<OperatorNode> TopologicalOperators(OperatorGraph graph, List<string> warnings, string name)
    {
        var byId = graph.Operators.ToDictionary(op => op.Id);
        var emitted = new HashSet<int>();
        var ordered = new List<OperatorNode>();
        while (ordered.Count < graph.Operators.Count)
        {
            var ready = graph.Operators
                .Where(op => !emitted.Contains(op.Id))
                .Where(op => graph.Edges
                    .Where(edge => edge.TargetId == op.Id && byId.ContainsKey(edge.SourceId))
                    .All(edge => emitted.Contains(edge.SourceId)))
                .OrderByDescending(op => op.Id)
                .ToList();
            if (ready.Count == 0)
            {
                warnings.Add($"{name}: operator graph has a cycle; remaining operators use declaration order");
                ordered.AddRange(graph.Operators.Where(op => !emitted.Contains(op.Id)));
                break;
            }

            foreach (var op in ready)
            {
                ordered.Add(op);
                emitted.Add(op.Id);
            }
        }

        return ordered;
    }

    private static string FormantExpression(string name, Voice voice, string ownerPath, ParameterMap parameters)
    {
        if (voice.FormantFrames.Count > 0)
        {
            if (voice.FormantFrames.Count == 1)
            {
                return StaticFormantExpression(name, voice.FormantFrames[0].Formants);
            }

            var frameCount = voice.FormantFrames.Count;
            var rate = parameters.Expression(OwnerField(ownerPath, "color/vowel_rate"), voice.FormantFrameRateHz);
            var position = $"wrap01(age * {rate}) * {F(frameCount)}";
            var frames = voice.FormantFrames.Select((frame, index) =>
            {
                var distance = $"min(abs(({position}) - {F(index)}), {F(frameCount)} - abs(({position}) - {F(index)}))";
                var weight = $"max(0.0, 1.0 - {distance})";
                return $"({StaticFormantExpression(name, frame.Formants)}) * ({weight})";
            });
            return string.Join(" + ", frames);
        }

        return StaticFormantExpression(name, voice.Formants);
    }

    private static string StaticFormantExpression(string name, IReadOnlyList<Formant> formants)
    {
        if (formants.Count == 0) return $"{name}_phased";
        var gainSum = Math.Max(formants.Sum(formant => Math.Abs(formant.Gain)), 0.001f);
        var parts = formants.Select(formant =>
        {
            var q = Math.Clamp(formant.FrequencyHz / Math.Max(formant.BandwidthHz, 10), 0.2f, 40);
            return $"({name}_phased : fi.resonbp({F(formant.FrequencyHz)}, {F(q)}, 1.0)) * {F(formant.Gain)}";
        });
        return $"({string.Join(" + ", parts)}) / {F(gainSum)}";
    }

    private static string ModExpressionForTarget(IEnumerable<ControlLane> controls, ModTarget target)
    {
        var expressions = controls.Where(control => control.Modulator.Target == target)
            .Select(control => ModExpression(control.Modulator))
            .ToList();
        return expressions.Count == 0 ? "0.0" : string.Join(" + ", expressions);
    }

    private static string ModExpressionForTarget(IEnumerable<Modulator> modulators, ModTarget target)
    {
        var expressions = modulators.Where(modulator => modulator.Target == target)
            .Select(ModExpression)
            .ToList();
        return expressions.Count == 0 ? "0.0" : string.Join(" + ", expressions);
    }

    private static string ModExpression(Modulator modulator)
    {
        var wave = modulator.Waveform switch
        {
            ModWaveform.Sine => "lfo_sin",
            ModWaveform.Triangle => "lfo_tri",
            ModWaveform.Square => "lfo_sq",
            ModWaveform.SampleHold => "lfo_hold",
            _ => throw new ArgumentOutOfRangeException()
        };
        return $"{F(modulator.Bias)} + {F(modulator.Depth)} * {wave}({F(modulator.FrequencyHz)}, {F(modulator.Phase)})";
    }

    private static readonly (ModTarget Target, string Name)[] ModTargets =
    [
        (ModTarget.Gain, "gain"),
        (ModTarget.Pitch, "pitch"),
        (ModTarget.Duty, "duty"),
        (ModTarget.LowPass, "lpf"),
        (ModTarget.HighPass, "hpf"),
        (ModTarget.Noise, "noise"),
        (ModTarget.Drive, "drive"),
        (ModTarget.Fold, "fold"),
        (ModTarget.FormantMix, "formant_mix"),
        (ModTarget.FmIndex, "fm_index")
    ];

    private static string F(float value) =>
        float.IsFinite(value) ? value.ToString("0.########", CultureInfo.InvariantCulture) : "0.0";

    private static string F(double value) =>
        double.IsFinite(value) ? value.ToString("0.########", CultureInfo.InvariantCulture) : "0.0";

    private static string FmDecay(float seconds) => seconds > 0 ? $"exp(-age / {F(Math.Max(seconds, 0.0001f))})" : "1.0";

    private static string FmDecay(string seconds, float defaultSeconds, bool isBound, string age = "age") =>
        defaultSeconds > 0 || isBound ? $"exp(-{age} / max({seconds}, 0.0001))" : "1.0";

    private static string ParameterIdentifier(int index) => $"patch_param_{index}";

    private static string ControlSurfaceIdentifier(int index) => $"control_surface_{index}";

    private static string VoicePath(int voiceIndex) => $"/voices/{voiceIndex}";

    private static string SpectralPath(int spectralIndex) => $"/spectral/{spectralIndex}";

    private static string OwnerField(string ownerPath, string field) => $"{ownerPath}/{field}";

    private static int GraphIndex(string name)
    {
        const string prefix = "opgraph_";
        return name.StartsWith(prefix, StringComparison.Ordinal) &&
               int.TryParse(name[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? index
            : 0;
    }

    private static string TerminalAreaExpression(
        SynthPatch patch,
        IReadOnlyDictionary<string, AcousticPath> paths,
        ParameterMap parameters,
        AcousticTerminal terminal)
    {
        if (!paths.TryGetValue(terminal.Path, out var path))
        {
            return "1.0";
        }

        return DeformedAreaExpression(
            parameters,
            path.AreaFunction,
            path.AreaControl,
            $"/acoustic/paths/{AcousticPathIndex(patch, path)}/area",
            Math.Clamp(terminal.Position, 0, 1));
    }

    private static string SegmentAreaExpression(
        SynthPatch patch,
        ParameterMap parameters,
        AcousticGraphSegment segment) =>
        DeformedAreaExpression(
            parameters,
            segment.Path.AreaFunction,
            segment.Path.AreaControl,
            $"/acoustic/paths/{AcousticPathIndex(patch, segment.Path)}/area",
            (segment.StartPosition + segment.EndPosition) * 0.5f);

    /// <summary>
    /// The one owner of the tract area model: cross-section area (cm^2) of a tract at a normalized position, as a Faust
    /// expression over the control surfaces under <paramref name="areaPath"/>. Acoustic graph terminals and segments and the
    /// vocal ladder's cells all read their area here. The base diameter is either the rest shape deformed by the Gaussian
    /// tongue and lip terms, or, when <paramref name="vowels"/> are given, the log-area blend of the measured vowel shapes
    /// weighted by the vowel_* surfaces (no tongue term; lip_opening is then a cap on the lip cells). The constriction term
    /// applies to either base.
    /// </summary>
    private static string DeformedAreaExpression(
        ParameterMap parameters,
        TractAreaFunction shape,
        AcousticAreaControl? area,
        string areaPath,
        float position,
        IReadOnlyList<VowelAreaShape>? vowels = null)
    {
        var restDiameter = shape.DiameterAt(position);
        if (area is null)
        {
            return F(Math.Max(0.000001f, restDiameter * restDiameter));
        }

        var sections = Math.Max(2, shape.Sections);
        var index = F(position * (sections - 1));
        var constrictionIndex = ScaledAreaIndex(parameters.Expression(OwnerField(areaPath, "constriction_index"), area.ConstrictionIndex), area.IndexScale);
        var constrictionDiameter = parameters.Expression(OwnerField(areaPath, "constriction_diameter"), area.ConstrictionDiameter);
        var constrictionWidth = $"max(0.001, {F(area.ConstrictionWidth)} * {F(sections)})";
        var lipOpening = parameters.Expression(OwnerField(areaPath, "lip_opening"), area.LipOpening);
        var lipWeight = MathF.Exp(0 - MathF.Pow((1 - position) / Math.Max(0.001f, area.LipWidth), 2));
        var constrictionWeight = $"exp(0.0 - pow(({index} - ({constrictionIndex})) / ({constrictionWidth}), 2.0))";
        string baseDiameter;
        if (vowels is { Count: > 0 })
        {
            // The cap applies to the cells inside the lip Gaussian's half-power region; elsewhere it is unbounded.
            var blended = VowelBlendDiameter(parameters, vowels, areaPath, position);
            baseDiameter = lipWeight >= 0.5f ? $"min({blended}, ({lipOpening}))" : blended;
            baseDiameter = $"({baseDiameter})";
        }
        else
        {
            var tongueIndex = ScaledAreaIndex(parameters.Expression(OwnerField(areaPath, "tongue_index"), area.TongueIndex), area.IndexScale);
            var tongueDiameter = parameters.Expression(OwnerField(areaPath, "tongue_diameter"), area.TongueDiameter);
            var tongueWidth = $"max(0.001, {F(area.TongueWidth)} * {F(sections)})";
            var tongueWeight = $"exp(0.0 - pow(({index} - ({tongueIndex})) / ({tongueWidth}), 2.0))";
            baseDiameter = $"({F(restDiameter)} + (({tongueDiameter}) - {F(restDiameter)}) * ({tongueWeight}) + (({lipOpening}) - {F(restDiameter)}) * {F(lipWeight)})";
        }

        var diameter = $"max(0.0, min({baseDiameter}, ({constrictionDiameter}) + max(0.0, ({baseDiameter}) - ({constrictionDiameter})) * (1.0 - ({constrictionWeight}))))";
        return $"(({diameter}) * ({diameter}))";

        static string ScaledAreaIndex(string expression, float scale) =>
            scale == 1 ? expression : $"(({expression}) * {F(scale)})";
    }

    // Diameter of the blend exp(sum_k w_k ln A_k / max(1e-3, sum_k w_k)) of the vowel shapes at one position, A_k read at that position
    // by linear interpolation in area. Weights below zero count as zero; when they sum to under 1e-3 the blend is the geometric mean of
    // the shapes (select2 picks it), so zero weights are a defined shape rather than NaN.
    private static string VowelBlendDiameter(ParameterMap parameters, IReadOnlyList<VowelAreaShape> vowels, string areaPath, float position)
    {
        var logs = vowels.Select(vowel => MathF.Log(Math.Max(0.000001f, StoryVowelAreas.AreaAt(vowel.Areas, position)))).ToArray();
        var weights = vowels.Select(vowel => $"max(0.0, {parameters.Expression(OwnerField(areaPath, StoryVowelAreas.SurfaceField(vowel.Name)), 0)})").ToArray();
        var total = $"({string.Join(" + ", weights)})";
        var numerator = $"({string.Join(" + ", weights.Select((weight, k) => $"{weight} * ({F(logs[k])})"))})";
        var geometricMean = F(MathF.Exp(logs.Average()));
        return $"sqrt(select2({total} < 0.001, exp({numerator} / max(0.001, {total})), {geometricMean}))";
    }

    private static WaveClockPolicy ResolveWaveClock(
        AcousticPortNetwork network,
        IReadOnlyDictionary<string, WaveClockPolicy> waveClocks,
        List<string> warnings,
        string voiceName)
    {
        if (network.WaveClock.Length == 0)
        {
            return new WaveClockPolicy("__default", WaveClockDelayStrategy.FractionalLinear, 1, 4096, 0);
        }

        if (waveClocks.TryGetValue(network.WaveClock, out var waveClock))
        {
            return waveClock;
        }

        warnings.Add($"{voiceName}: acoustic network `{network.Name}` references missing wave clock `{network.WaveClock}`; using fractional linear delay");
        return new WaveClockPolicy("__missing", WaveClockDelayStrategy.FractionalLinear, 1, 4096, 0);
    }

    private static string SegmentDelayExpression(AcousticGraphSegment segment)
    {
        var segmentLengthMeters = Math.Max(0.000001f, (segment.EndPosition - segment.StartPosition) * segment.Path.AreaFunction.LengthMeters);
        return $"max(0.000001, {F(segmentLengthMeters / segment.Path.PropagationSpeedMetersPerSecond)} * ma.SR)";
    }

    private static string SegmentLossExpression(string voiceName, AcousticGraphSegment segment)
    {
        var baseLoss = F(Math.Clamp(segment.Path.Loss, 0, 1));
        var area = $"{voiceName}_graph_segment_area_{segment.Index}";
        var apertureLoss = segment.Path.LossModel switch
        {
            AcousticLossModel.None => "1.0",
            AcousticLossModel.Viscous => $"sqrt(clip01(({area}) / max(0.000001, ({area}) + 0.020)))",
            AcousticLossModel.Birkholz2024 => $"sqrt(clip01(({area}) / max(0.000001, ({area}) + 0.012))) * (0.998 - 0.010 * clip01(0.080 / max(0.000001, ({area}) + 0.080)))",
            AcousticLossModel.Wall => $"(0.996 - 0.018 * clip01(0.050 / max(0.000001, ({area}) + 0.050)))",
            _ => $"sqrt(clip01(({area}) / max(0.000001, ({area}) + 0.02)))"
        };
        return $"clip01(({baseLoss}) * ({apertureLoss}))";
    }

    private static int SegmentMaxDelay(AcousticGraphSegment segment, WaveClockPolicy waveClock)
    {
        var maxAt44k = (int)MathF.Ceiling(Math.Max(1, (segment.EndPosition - segment.StartPosition) * segment.Path.AreaFunction.LengthMeters / segment.Path.PropagationSpeedMetersPerSecond * 44100) + 4);
        return Math.Max(maxAt44k, Math.Max(1, waveClock.MaxDelaySamples));
    }

    private static string WaveClockDelayExpression(WaveClockPolicy waveClock, int maxDelay, string delayExpression)
    {
        var delay = $"min({F(maxDelay - 1)}, max({F(WaveClockMinimumDelay(waveClock))}, {delayExpression}))";
        return waveClock.Strategy switch
        {
            WaveClockDelayStrategy.UnitGrid => $"de.delay({maxDelay}, int({delay}))",
            WaveClockDelayStrategy.HalfSampleGrid => $"de.fdelay({maxDelay}, round({delay} * 2.0) * 0.5)",
            WaveClockDelayStrategy.FractionalLagrange => $"de.fdelayltv({Math.Clamp(waveClock.FractionalOrder, 1, 5)}, {maxDelay}, {delay})",
            WaveClockDelayStrategy.FractionalThiran => $"de.fdelay{Math.Clamp(waveClock.FractionalOrder, 1, 4)}a({maxDelay}, {delay})",
            WaveClockDelayStrategy.CrossfadedVariable => $"de.fdelayltv({Math.Clamp(waveClock.FractionalOrder, 1, 5)}, {maxDelay}, {delay})",
            _ => $"de.fdelay({maxDelay}, {delay})"
        };
    }

    private static float WaveClockMinimumDelay(WaveClockPolicy waveClock) =>
        waveClock.Strategy switch
        {
            WaveClockDelayStrategy.UnitGrid => 1.0f,
            WaveClockDelayStrategy.HalfSampleGrid => 0.5f,
            WaveClockDelayStrategy.FractionalThiran => Math.Clamp(waveClock.FractionalOrder, 1, 4) - 0.5f,
            WaveClockDelayStrategy.FractionalLagrange => (Math.Clamp(waveClock.FractionalOrder, 1, 5) - 1) * 0.5f,
            WaveClockDelayStrategy.CrossfadedVariable => (Math.Clamp(waveClock.FractionalOrder, 1, 5) - 1) * 0.5f,
            _ => 0.000001f
        };

    private static string ConnectionPortAreaExpression(string voiceName, AcousticTerminal terminal, int nodePortCount) =>
        $"({voiceName}_graph_terminal_area_{SafeIdentifier(terminal.Name)} / {F(Math.Max(1, nodePortCount))})";

    private static void EmitConnectionScatter(
        StringBuilder source,
        string voiceName,
        AcousticConnection connection,
        string safeConnection,
        IReadOnlyList<(AcousticGraphNode node, AcousticTerminal terminal, AcousticGraphPort port, int nodePortCount)> ports,
        FaustExportOptions options,
        List<string> debugProbeKeepAlive)
    {
        if (connection.Law == AcousticConnectionLaw.Bypass)
        {
            EmitBypassConnection(source, voiceName, connection, safeConnection, ports);
            return;
        }

        var portItems = ports.ToList();
        var areaExpressions = new Dictionary<AcousticGraphPort, string>();
        foreach (var item in portItems)
        {
            areaExpressions[item.port] = ConnectionAreaExpression(voiceName, item);
        }

        var areaSum = string.Join(" + ", portItems.Select(item => areaExpressions[item.port]));
        var coupling = $"{voiceName}_graph_connection_coupling_{safeConnection}";
        var loss = $"{voiceName}_graph_connection_loss_{safeConnection}";
        foreach (var item in portItems)
        {
            var incoming = GraphIncoming(voiceName, item.port);
            var outgoing = GraphOutgoing(voiceName, item.port);
            var sourceInjection = NodeSourceIdentifier(voiceName, item.node);
            var reflection = $"{voiceName}_graph_connection_reflection_{safeConnection}_{SafeIdentifier(item.terminal.Name)}_{item.port.Segment.Index}_{(item.port.AtStart ? "start" : "end")}";
            var otherIncoming = string.Join(" + ", portItems.Where(other => other.port != item.port).Select(other => GraphIncoming(voiceName, other.port)));
            var scattered = $"{voiceName}_graph_connection_scattered_{safeConnection}_{SafeIdentifier(item.terminal.Name)}_{item.port.Segment.Index}_{(item.port.AtStart ? "start" : "end")}";
            source.AppendLine($"    {reflection} = (2.0 * ({areaExpressions[item.port]}) - ({areaSum})) / max(0.000001, {areaSum});");
            source.AppendLine($"    {scattered} = {reflection} * {incoming} + (1.0 + {reflection}) * ({otherIncoming});");
            source.AppendLine($"    {outgoing} = (({scattered}) * ({coupling}) + {incoming} * (1.0 - ({coupling})) + ({sourceInjection}) / {F(Math.Max(1, item.nodePortCount))}) * {loss};");
        }
        var energyIn = string.Join(" + ", portItems.Select(item => $"({areaExpressions[item.port]}) * pow({GraphIncoming(voiceName, item.port)}, 2.0)"));
        var energyOut = string.Join(" + ", portItems.Select(item => $"({areaExpressions[item.port]}) * pow({GraphOutgoing(voiceName, item.port)}, 2.0)"));
        source.AppendLine($"    {voiceName}_graph_connection_energy_in_{safeConnection} = {ProbeSignal(options, $"/debug/{voiceName}/connection/{connection.Name}/energy_in", energyIn, 0, 4)};");
        source.AppendLine($"    {voiceName}_graph_connection_energy_out_{safeConnection} = {ProbeSignal(options, $"/debug/{voiceName}/connection/{connection.Name}/energy_out", energyOut, 0, 4)};");
        debugProbeKeepAlive.Add($"{voiceName}_graph_connection_energy_in_{safeConnection}");
        debugProbeKeepAlive.Add($"{voiceName}_graph_connection_energy_out_{safeConnection}");
    }

    private static void EmitBypassConnection(
        StringBuilder source,
        string voiceName,
        AcousticConnection connection,
        string safeConnection,
        IReadOnlyList<(AcousticGraphNode node, AcousticTerminal terminal, AcousticGraphPort port, int nodePortCount)> ports)
    {
        var coupling = $"{voiceName}_graph_connection_coupling_{safeConnection}";
        var loss = $"{voiceName}_graph_connection_loss_{safeConnection}";
        foreach (var item in ports)
        {
            var incoming = GraphIncoming(voiceName, item.port);
            var outgoing = GraphOutgoing(voiceName, item.port);
            var sourceInjection = NodeSourceIdentifier(voiceName, item.node);
            var otherIncoming = ports.Count == 1
                ? incoming
                : $"(({string.Join(" + ", ports.Where(other => other.port != item.port).Select(other => GraphIncoming(voiceName, other.port)))}) / {F(ports.Count - 1)})";
            source.AppendLine($"    {outgoing} = (({otherIncoming}) * ({coupling}) + {incoming} * (1.0 - ({coupling})) + ({sourceInjection}) / {F(Math.Max(1, item.nodePortCount))}) * {loss};");
        }
    }

    private static string ConnectionAreaExpression(
        string voiceName,
        (AcousticGraphNode node, AcousticTerminal terminal, AcousticGraphPort port, int nodePortCount) item) =>
        item.terminal.Kind == AcousticTerminalKind.Junction &&
        item.terminal.Port.Length == 0 &&
        item.node.Terminals.Count == 1
            ? GraphPortArea(voiceName, item.port)
            : ConnectionPortAreaExpression(voiceName, item.terminal, item.nodePortCount);

    private static bool TryEmitTwoPortPathScatter(
        StringBuilder source,
        string voiceName,
        AcousticGraphNode node,
        IReadOnlyList<AcousticGraphPort> ports,
        string sourceInjection,
        FaustExportOptions options,
        List<string> debugProbeKeepAlive)
    {
        if (ports.Count != 2 ||
            !ports[0].Segment.Path.Name.Equals(ports[1].Segment.Path.Name, StringComparison.OrdinalIgnoreCase) ||
            node.Terminals.Any(terminal =>
                terminal.Kind != AcousticTerminalKind.Junction &&
                terminal.Kind != AcousticTerminalKind.Source &&
                terminal.Kind != AcousticTerminalKind.Contact))
        {
            return false;
        }

        var left = ports.OrderBy(port => port.Segment.StartPosition).First();
        var right = ports.OrderByDescending(port => port.Segment.EndPosition).First();
        var leftArea = GraphPortArea(voiceName, left);
        var rightArea = GraphPortArea(voiceName, right);
        var leftIncoming = GraphIncoming(voiceName, left);
        var rightIncoming = GraphIncoming(voiceName, right);
        var leftOutgoing = GraphOutgoing(voiceName, left);
        var rightOutgoing = GraphOutgoing(voiceName, right);
        var reflection = $"{voiceName}_graph_area_reflection_{node.Name}";
        var contactRelease = EmitGraphContactClosureRelease(source, voiceName, node, ports, options);

        source.AppendLine($"    {reflection} = (({leftArea}) - ({rightArea})) / max(0.000001, ({leftArea}) + ({rightArea}));");
        source.AppendLine($"    {rightOutgoing} = {leftIncoming} - {reflection} * ({leftIncoming} + {rightIncoming}) + ({sourceInjection}) / 2 + ({contactRelease}) * 0.80;");
        source.AppendLine($"    {leftOutgoing} = {rightIncoming} + {reflection} * ({leftIncoming} + {rightIncoming}) + ({sourceInjection}) / 2 + ({contactRelease}) * 0.20;");
        var energyIn = $"({leftArea}) * pow({leftIncoming}, 2.0) + ({rightArea}) * pow({rightIncoming}, 2.0)";
        var energyOut = $"({leftArea}) * pow({leftOutgoing}, 2.0) + ({rightArea}) * pow({rightOutgoing}, 2.0)";
        source.AppendLine($"    {voiceName}_graph_area_energy_in_{node.Name} = {ProbeSignal(options, $"/debug/{voiceName}/area/{node.Name}/energy_in", energyIn, 0, 4)};");
        source.AppendLine($"    {voiceName}_graph_area_energy_out_{node.Name} = {ProbeSignal(options, $"/debug/{voiceName}/area/{node.Name}/energy_out", energyOut, 0, 4)};");
        debugProbeKeepAlive.Add($"{voiceName}_graph_area_energy_in_{node.Name}");
        debugProbeKeepAlive.Add($"{voiceName}_graph_area_energy_out_{node.Name}");
        return true;
    }

    private static bool TryEmitRadiationBoundaryScatter(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        AcousticGraphNode node,
        IReadOnlyList<AcousticGraphPort> ports,
        string sourceInjection,
        IReadOnlyDictionary<string, AcousticRadiationPort> radiation,
        ParameterMap parameters,
        FaustExportOptions options,
        List<string> debugProbeKeepAlive)
    {
        if (ports.Count != 1)
        {
            return false;
        }

        var terminal = node.Terminals.FirstOrDefault(terminal =>
            terminal.Kind == AcousticTerminalKind.Radiation &&
            radiation.ContainsKey(terminal.Port.Length == 0 ? terminal.Name : terminal.Port));
        if (terminal is null)
        {
            return false;
        }

        var radiationPort = radiation[terminal.Port.Length == 0 ? terminal.Name : terminal.Port];
        var radiationIndex = AcousticRadiationPortIndex(patch, radiationPort);
        var radiationPath = $"/acoustic/radiation/{radiationIndex}";
        var safeTerminal = SafeIdentifier(terminal.Name);
        var port = ports[0];
        var incoming = GraphIncoming(voiceName, port);
        var outgoing = GraphOutgoing(voiceName, port);
        var reflection = $"{voiceName}_graph_terminal_reflection_{safeTerminal}";
        var loss = $"clip01({parameters.Expression(OwnerField(radiationPath, "loss"), radiationPort.Loss)})";
        var highpass = $"{voiceName}_graph_radiation_highpass_{safeTerminal}";
        var admittance = $"{voiceName}_graph_radiation_admittance_{safeTerminal}";
        var differentiation = $"{voiceName}_graph_radiation_differentiation_{safeTerminal}";
        var load = $"{voiceName}_graph_radiation_boundary_load_{safeTerminal}";
        var raw = $"{voiceName}_graph_radiation_reflected_raw_{safeTerminal}";
        var loaded = $"{voiceName}_graph_radiation_reflected_loaded_{safeTerminal}";

        source.AppendLine($"    {load} = {ProbeSignal(options, $"/debug/{voiceName}/radiation/{terminal.Name}/boundary_load", $"clip01(({admittance}) * ({differentiation}) * ({loss}))", 0, 1)};");
        source.AppendLine($"    {raw} = ({incoming}) * ({reflection}) + ({sourceInjection});");
        source.AppendLine($"    {loaded} = ({raw}) * (1.0 - ({load})) + (({raw}) : fi.lowpass(1, {highpass})) * ({load});");
        source.AppendLine($"    {outgoing} = {loaded};");
        debugProbeKeepAlive.Add(load);
        return true;
    }

    private static void EmitUnconnectedNodeAreaScatter(
        StringBuilder source,
        string voiceName,
        AcousticGraphNode node,
        IReadOnlyList<AcousticGraphPort> ports,
        string sourceInjection,
        FaustExportOptions options,
        List<string> debugProbeKeepAlive)
    {
        var areaSum = string.Join(" + ", ports.Select(port => GraphPortArea(voiceName, port)));
        foreach (var port in ports)
        {
            var incoming = GraphIncoming(voiceName, port);
            var outgoing = GraphOutgoing(voiceName, port);
            var area = GraphPortArea(voiceName, port);
            var reflection = $"{voiceName}_graph_node_area_reflection_{node.Name}_{port.Segment.Index}_{(port.AtStart ? "start" : "end")}";
            var otherIncoming = string.Join(" + ", ports.Where(other => other != port).Select(other => GraphIncoming(voiceName, other)));
            var scattered = $"{voiceName}_graph_node_area_scattered_{node.Name}_{port.Segment.Index}_{(port.AtStart ? "start" : "end")}";
            source.AppendLine($"    {reflection} = (2.0 * ({area}) - ({areaSum})) / max(0.000001, {areaSum});");
            source.AppendLine($"    {scattered} = {reflection} * {incoming} + (1.0 + {reflection}) * ({otherIncoming});");
            source.AppendLine($"    {outgoing} = {scattered} + ({sourceInjection}) / {F(Math.Max(1, ports.Count))};");
        }

        var energyIn = string.Join(" + ", ports.Select(port => $"({GraphPortArea(voiceName, port)}) * pow({GraphIncoming(voiceName, port)}, 2.0)"));
        var energyOut = string.Join(" + ", ports.Select(port => $"({GraphPortArea(voiceName, port)}) * pow({GraphOutgoing(voiceName, port)}, 2.0)"));
        source.AppendLine($"    {voiceName}_graph_node_area_energy_in_{node.Name} = {ProbeSignal(options, $"/debug/{voiceName}/node/{node.Name}/area_energy_in", energyIn, 0, 4)};");
        source.AppendLine($"    {voiceName}_graph_node_area_energy_out_{node.Name} = {ProbeSignal(options, $"/debug/{voiceName}/node/{node.Name}/area_energy_out", energyOut, 0, 4)};");
        debugProbeKeepAlive.Add($"{voiceName}_graph_node_area_energy_in_{node.Name}");
        debugProbeKeepAlive.Add($"{voiceName}_graph_node_area_energy_out_{node.Name}");
    }

    private static string ProbeSignal(FaustExportOptions options, string label, string expression, float min, float max) =>
        options.DebugProbeUi
            ? $"attach(({expression}), ({expression}) : vbargraph(\"{Escape(label)}\", {F(min)}, {F(max)}))"
            : expression;

    private static string MaxExpression(IEnumerable<string> expressions)
    {
        using var enumerator = expressions.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            return "0.000001";
        }

        var expression = enumerator.Current;
        while (enumerator.MoveNext())
        {
            expression = $"max({expression}, {enumerator.Current})";
        }

        return expression;
    }

    private static string NodeSourceIdentifier(string voiceName, AcousticGraphNode node) =>
        $"{voiceName}_graph_node_source_{node.Name}";

    private static string EmitNodeSourceExpression(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        AcousticGraphNode node,
        IReadOnlyList<AcousticGraphPort> nodePorts,
        IReadOnlyDictionary<string, AcousticSourcePort> sources,
        string frequency,
        ParameterMap parameters,
        FaustExportOptions options)
    {
        var sourceTerms = node.Terminals
            .Where(terminal => terminal.Kind == AcousticTerminalKind.Source && sources.ContainsKey(terminal.Port.Length == 0 ? terminal.Name : terminal.Port))
            .Select(terminal =>
            {
                var sourceName = terminal.Port.Length == 0 ? terminal.Name : terminal.Port;
                var port = sources[sourceName];
                return port.Kind == AcousticSourceKind.TurbulenceJet
                    ? EmitGraphTurbulenceSourceExpression(source, patch, voiceName, node, nodePorts, sourceName, port, parameters, options)
                    : EmitGraphLoadedSourceExpression(source, patch, voiceName, node, sourceName, port, frequency, parameters, options);
            })
            .ToList();
        return sourceTerms.Count == 0 ? "0.0" : string.Join(" + ", sourceTerms);
    }

    private static string EmitGraphLoadedSourceExpression(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        AcousticGraphNode node,
        string sourceName,
        AcousticSourcePort port,
        string frequency,
        ParameterMap parameters,
        FaustExportOptions options)
    {
        var safeSource = SafeIdentifier(sourceName);
        var safeNode = SafeIdentifier(node.Name);
        var prefix = $"{voiceName}_graph_source_{safeSource}_{safeNode}";
        var localPressure = $"{voiceName}_graph_node_incident_pressure_{node.Name}";
        source.AppendLine($"    {prefix}_load_pressure = {localPressure};");
        if (IsTissueValveSource(port))
        {
            EmitGraphTissueValveSourceExpression(source, patch, voiceName, node, sourceName, port, frequency, parameters, localPressure, options);
        }
        else
        {
            source.AppendLine($"    {prefix}_out = {AcousticSourceExpression(patch, port, frequency, parameters, localPressure)};");
        }
        return $"{prefix}_out";
    }

    private static void EmitGraphTissueValveSourceExpression(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        AcousticGraphNode node,
        string sourceName,
        AcousticSourcePort port,
        string frequency,
        ParameterMap parameters,
        string localPressure,
        FaustExportOptions options)
    {
        var index = AcousticSourcePortIndex(patch, port);
        var path = $"/acoustic/sources/{index}";
        var safeSource = SafeIdentifier(sourceName);
        var safeNode = SafeIdentifier(node.Name);
        var prefix = $"{voiceName}_graph_source_{safeSource}_{safeNode}";
        var pressure = $"clip01({parameters.Expression(OwnerField(path, "pressure"), port.Pressure)})";
        var tension = $"clip01({parameters.Expression(OwnerField(path, "tension"), port.Tension)})";
        var opening = $"max(0.0, {parameters.Expression(OwnerField(path, "opening"), port.Opening)})";
        var noise = $"clip01({parameters.Expression(OwnerField(path, "noise"), port.Noise)})";
        var balance = $"({parameters.Expression(OwnerField(path, "balance"), port.Balance)}) * ({SourcePositionWeightExpression(port, path, parameters)})";
        var mass = $"max(0.02, {parameters.Expression(OwnerField(path, "mass"), port.Mass)})";
        var damping = $"max(0.0, {parameters.Expression(OwnerField(path, "damping"), port.Damping)})";
        var stiffness = $"max(0.0, {parameters.Expression(OwnerField(path, "stiffness"), port.Stiffness)})";
        var saturation = $"max(0.0, {parameters.Expression(OwnerField(path, "saturation"), port.Saturation)})";
        var flowScale = $"max(0.0, {parameters.Expression(OwnerField(path, "flow_scale"), port.FlowScale * MathF.Max(0, port.Drive))})";
        var tissueLoss = $"clip01({parameters.Expression(OwnerField(path, "tissue_loss"), port.TissueLoss)})";
        var apertureShape = $"clip01({parameters.Expression(OwnerField(path, "aperture_shape"), port.ApertureShape)})";
        var flowLoss = $"max(0.0, {parameters.Expression(OwnerField(path, "flow_loss"), port.FlowLoss)})";
        var loadCoupling = $"max(0.0, {parameters.Expression(OwnerField(path, "load_coupling"), port.LoadCoupling)})";
        var restOpening = $"max(0.0, {parameters.Expression(OwnerField(path, "rest_opening"), port.RestOpening)})";
        var upperMass = $"max(0.02, {parameters.Expression(OwnerField(path, "upper_mass"), port.UpperMass)})";
        var lowerMass = $"max(0.02, {parameters.Expression(OwnerField(path, "lower_mass"), port.LowerMass)})";
        var upperStiffness = $"max(0.0, {parameters.Expression(OwnerField(path, "upper_stiffness"), port.UpperStiffness)})";
        var lowerStiffness = $"max(0.0, {parameters.Expression(OwnerField(path, "lower_stiffness"), port.LowerStiffness)})";
        var couplingStiffness = $"max(0.0, {parameters.Expression(OwnerField(path, "coupling_stiffness"), port.CouplingStiffness)})";
        var collisionStiffness = $"max(0.0, {parameters.Expression(OwnerField(path, "collision_stiffness"), port.CollisionStiffness)})";
        var collisionDamping = $"max(0.0, {parameters.Expression(OwnerField(path, "collision_damping"), port.CollisionDamping)})";
        var verticalPhase = $"clip01({parameters.Expression(OwnerField(path, "vertical_phase"), port.VerticalPhase)})";
        var reservoirPressure = $"max(0.0, {parameters.Expression(OwnerField(path, "reservoir_pressure"), port.ReservoirPressure)})";
        var downstreamPressure = $"max(0.0, {parameters.Expression(OwnerField(path, "downstream_pressure"), port.DownstreamPressure)})";
        var hasExplicitStiffness = port.Stiffness > 0 || parameters.IsBound(OwnerField(path, "stiffness"));
        var effectiveStiffness = hasExplicitStiffness
            ? $"max(0.00002, ({stiffness}) * (0.55 + 1.10 * ({tension})))"
            : $"{prefix}_stiffness_hint * (0.35 + 1.65 * ({tension}))";

        source.AppendLine($"    {prefix}_stiffness_hint = max(0.00002, min(0.16, pow(2.0 * ma.PI * max(20.0, {frequency}) / ma.SR, 2.0)));");
        source.AppendLine($"    {prefix}_flow_scale = {flowScale};");
        source.AppendLine($"    {prefix}_tissue_loss = {tissueLoss};");
        source.AppendLine($"    {prefix}_aperture_shape = {apertureShape};");
        source.AppendLine($"    {prefix}_flow_loss = {flowLoss};");
        source.AppendLine($"    {prefix}_reservoir_pressure = ({pressure}) * ({reservoirPressure});");
        source.AppendLine($"    {prefix}_downstream_pressure = ({downstreamPressure}) + ({loadCoupling}) * ma.tanh({prefix}_load_pressure);");
        source.AppendLine($"    {prefix}_pressure_drive = {ProbeSignal(options, $"/debug/{voiceName}/source/{sourceName}/{node.Name}/pressure_drive", $"max(0.0, {prefix}_reservoir_pressure - {prefix}_downstream_pressure)", 0, 1)};");
        source.AppendLine($"    {prefix}_stiffness = {effectiveStiffness};");
        source.AppendLine($"    {prefix}_modal_frequency = max(45.0, min(10000.0, (ma.SR / (2.0 * ma.PI)) * sqrt(max(0.00002, {prefix}_stiffness) / ({mass}))));");
        source.AppendLine($"    {prefix}_load_detune = 1.0 - 0.035 * ma.tanh({prefix}_load_pressure * ({loadCoupling}));");
        source.AppendLine($"    {prefix}_oscillation_threshold = 0.030 + 0.070 * ({damping}) + 0.080 * {prefix}_tissue_loss + 0.18 * clip01({opening});");
        source.AppendLine($"    {prefix}_oscillation_gate = clip01(({prefix}_pressure_drive - {prefix}_oscillation_threshold) * (3.0 + 1.6 * max(0.0, 1.0 - ({damping}))));");
        source.AppendLine($"    {prefix}_modal_q = 3.0 + 22.0 * clip01(({pressure}) * (1.0 - 0.45 * ({damping}) - 0.35 * {prefix}_tissue_loss) + 0.35 * ({tension}));");
        source.AppendLine($"    {prefix}_modal_seed = (no.noise * 0.018 + {prefix}_pressure_drive * max(0.0, 0.22 - clip01({opening})) * 0.16);");
        source.AppendLine($"    {prefix}_modal_ring = {prefix}_modal_seed : fi.resonbp({prefix}_modal_frequency, {prefix}_modal_q, 1);");
        source.AppendLine($"    {prefix}_modal_oscillator = os.osc({prefix}_modal_frequency * {prefix}_load_detune) * {prefix}_oscillation_gate;");
        source.AppendLine($"    {prefix}_modal_tissue = {ProbeSignal(options, $"/debug/{voiceName}/source/{sourceName}/{node.Name}/modal_tissue", $"({prefix}_modal_oscillator * (0.70 + 0.80 * ({tension})) + {prefix}_modal_ring * 0.35) * max(0.0, 1.0 - 0.35 * ({damping}) - 0.45 * {prefix}_tissue_loss)", -1, 1)};");
        switch (port.Law)
        {
            case AcousticValveLaw.TwoMass:
            case AcousticValveLaw.BodyCover:
                source.AppendLine($"    {prefix}_upper_stiffness_effective = max(({upperStiffness}), {prefix}_stiffness * (0.80 + 0.45 * ({tension})));");
                source.AppendLine($"    {prefix}_lower_stiffness_effective = max(({lowerStiffness}), {prefix}_stiffness * (1.05 + 0.55 * ({tension})));");
                source.AppendLine($"    {prefix}_coupling_stiffness = ({couplingStiffness}) * (1.0 + 1.5 * ({tension}));");
                source.AppendLine($"    {prefix}_lower_velocity_decay = min(0.9995, max(0.20, 1.0 - ((0.010 + 0.090 * ({damping}) + 0.040 * ({collisionDamping}) + 0.055 * {prefix}_tissue_loss) / ({lowerMass}))));");
                source.AppendLine($"    {prefix}_upper_velocity_decay = min(0.9995, max(0.20, 1.0 - ((0.012 + 0.105 * ({damping}) + 0.030 * ({collisionDamping}) + 0.055 * {prefix}_tissue_loss) / ({upperMass}))));");
                source.AppendLine($"    {prefix}_lower_force = ({prefix}_pressure_drive * (0.0005 + 0.0028 * (1.0 - clip01({opening}))) - ({loadCoupling}) * {prefix}_load_pressure * 0.0012) / ({lowerMass});");
                source.AppendLine($"    {prefix}_upper_force = ({prefix}_pressure_drive * (0.0003 + 0.0018 * (1.0 - clip01({opening}))) - ({loadCoupling}) * {prefix}_load_pressure * 0.0008) / ({upperMass});");
                source.AppendLine($"    {prefix}_lower_velocity = {prefix}_lower_force : + ~ *({prefix}_lower_velocity_decay / (1.0 + 10.0 * {prefix}_lower_stiffness_effective + {prefix}_coupling_stiffness + 0.4 * ({saturation})));");
                source.AppendLine($"    {prefix}_upper_velocity = ({prefix}_upper_force + {prefix}_lower_velocity * {prefix}_coupling_stiffness * 0.35) : + ~ *({prefix}_upper_velocity_decay / (1.0 + 10.0 * {prefix}_upper_stiffness_effective + {prefix}_coupling_stiffness + 0.4 * ({saturation})));");
                source.AppendLine($"    {prefix}_lower_displacement = {prefix}_lower_velocity : + ~ *(min(0.9998, max(0.20, 1.0 - 0.0008 / ({lowerMass}))));");
                source.AppendLine($"    {prefix}_upper_displacement = {prefix}_upper_velocity : + ~ *(min(0.9998, max(0.20, 1.0 - 0.0008 / ({upperMass}))));");
                source.AppendLine($"    {prefix}_collision = ({collisionStiffness}) * max(0.0, 0.0 - (({restOpening}) + ({opening}) + {prefix}_upper_displacement));");
                source.AppendLine($"    {prefix}_displacement = {prefix}_lower_displacement * (1.0 - ({verticalPhase})) + ({prefix}_upper_displacement - {prefix}_collision) * ({verticalPhase});");
                break;
            default:
                source.AppendLine($"    {prefix}_velocity_decay = min(0.9995, max(0.20, 1.0 - ((0.008 + 0.08 * ({damping}) + 0.055 * {prefix}_tissue_loss) / ({mass}))));");
                source.AppendLine($"    {prefix}_displacement_decay = min(0.9998, max(0.20, 1.0 - 0.0008 / ({mass})));");
                source.AppendLine($"    {prefix}_force = ({prefix}_pressure_drive * (0.0004 + 0.0024 * (1.0 - clip01({opening}))) - ({loadCoupling}) * {prefix}_load_pressure * 0.001) / ({mass});");
                source.AppendLine($"    {prefix}_velocity = {prefix}_force : + ~ *({prefix}_velocity_decay / (1.0 + 10.0 * {prefix}_stiffness + 0.4 * ({saturation})));");
                source.AppendLine($"    {prefix}_displacement = {prefix}_velocity : + ~ *({prefix}_displacement_decay / (1.0 + 1.5 * {prefix}_stiffness));");
                break;
        }
        source.AppendLine($"    {prefix}_aperture_linear = max(0.0, ({restOpening}) + ({opening}) + {prefix}_displacement - ({saturation}) * pow({prefix}_displacement, 3.0));");
        source.AppendLine($"    {prefix}_aperture = {ProbeSignal(options, $"/debug/{voiceName}/source/{sourceName}/{node.Name}/aperture", $"{prefix}_aperture_linear * (1.0 - 0.55 * {prefix}_aperture_shape) + pow({prefix}_aperture_linear, 2.0) * (0.55 * {prefix}_aperture_shape)", 0, 2)};");
        source.AppendLine($"    {prefix}_flow_resistance = 1.0 + {prefix}_flow_loss * (0.35 + 1.8 / max(0.035, {prefix}_aperture + ({restOpening})));");
        source.AppendLine($"    {prefix}_turbulence = no.noise : fi.highpass(2, 1200.0 + 2800.0 * clip01(1.0 - {prefix}_aperture));");
        source.AppendLine($"    {prefix}_voicing = {prefix}_modal_tissue * (0.18 + 1.45 * ({tension}));");
        source.AppendLine($"    {prefix}_flow = {ProbeSignal(options, $"/debug/{voiceName}/source/{sourceName}/{node.Name}/flow", $"ma.tanh((({prefix}_pressure_drive * {prefix}_aperture * (1.5 + 3.5 * {prefix}_flow_scale)) + ({prefix}_voicing * {prefix}_pressure_drive * (0.45 + 1.55 * ({tension})))) / {prefix}_flow_resistance)", -1, 1)};");
        source.AppendLine($"    {prefix}_noise = {prefix}_turbulence * ({noise}) * {prefix}_pressure_drive * clip01({prefix}_aperture) * (1.0 - 0.55 * ({tension})) / {prefix}_flow_resistance;");
        source.AppendLine($"    {prefix}_out = {ProbeSignal(options, $"/debug/{voiceName}/source/{sourceName}/{node.Name}/out", $"({prefix}_flow * {prefix}_flow_scale * (0.55 + 2.6 * {prefix}_pressure_drive) + {prefix}_noise) * ({balance})", -2, 2)};");
    }

    private static string EmitGraphContactClosureRelease(
        StringBuilder source,
        string voiceName,
        AcousticGraphNode node,
        IReadOnlyList<AcousticGraphPort> nodePorts,
        FaustExportOptions options)
    {
        var contacts = node.Terminals
            .Where(terminal => terminal.Kind == AcousticTerminalKind.Contact)
            .ToArray();
        if (contacts.Length == 0)
        {
            return "0.0";
        }

        var localPressure = $"{voiceName}_graph_node_incident_pressure_{node.Name}";
        var releases = new List<string>();
        foreach (var terminal in contacts)
        {
            var safeTerminal = SafeIdentifier(terminal.Name);
            var prefix = $"{voiceName}_graph_contact_{safeTerminal}_{node.Name}";
            var terminalArea = $"{voiceName}_graph_terminal_area_{safeTerminal}";
            var drive = ContactReservoirDriveExpression(voiceName, node, nodePorts, localPressure);
            source.AppendLine($"    {prefix}_closure = {ProbeSignal(options, $"/debug/{voiceName}/contact/{terminal.Name}/{node.Name}/closure", $"clip01((0.0144 - ({terminalArea})) / 0.0144)", 0, 1)};");
            source.AppendLine($"    {prefix}_release = {ProbeSignal(options, $"/debug/{voiceName}/contact/{terminal.Name}/{node.Name}/release", $"(max(0.0, ({prefix}_closure : mem) - {prefix}_closure) : + ~ *(0.994))", 0, 1)};");
            source.AppendLine($"    {prefix}_reservoir_drive = {ProbeSignal(options, $"/debug/{voiceName}/contact/{terminal.Name}/{node.Name}/reservoir_drive", drive, 0, 2)};");
            source.AppendLine($"    {prefix}_reservoir = {ProbeSignal(options, $"/debug/{voiceName}/contact/{terminal.Name}/{node.Name}/reservoir", $"({prefix}_reservoir_drive * {prefix}_closure) : + ~ *(0.998)", 0, 2)};");
            source.AppendLine($"    {prefix}_release_pressure = 0.16 + 5.80 * clip01({prefix}_reservoir);");
            source.AppendLine($"    {prefix}_out = {ProbeSignal(options, $"/debug/{voiceName}/contact/{terminal.Name}/{node.Name}/out", $"{prefix}_release * {prefix}_release_pressure", -2, 2)};");
            releases.Add($"{prefix}_out");
        }

        return releases.Count == 1 ? releases[0] : $"({string.Join(" + ", releases)})";
    }

    private static string EmitGraphTurbulenceSourceExpression(
        StringBuilder source,
        SynthPatch patch,
        string voiceName,
        AcousticGraphNode node,
        IReadOnlyList<AcousticGraphPort> nodePorts,
        string sourceName,
        AcousticSourcePort port,
        ParameterMap parameters,
        FaustExportOptions options)
    {
        var index = AcousticSourcePortIndex(patch, port);
        var path = $"/acoustic/sources/{index}";
        var safeSource = SafeIdentifier(sourceName);
        var safeNode = SafeIdentifier(node.Name);
        var prefix = $"{voiceName}_graph_source_{safeSource}_{safeNode}";
        var localPressure = $"{voiceName}_graph_node_incident_pressure_{node.Name}";
        var pressure = $"clip01({parameters.Expression(OwnerField(path, "pressure"), port.Pressure)})";
        var opening = $"max(0.0, {parameters.Expression(OwnerField(path, "opening"), port.Opening)})";
        var noise = $"clip01({parameters.Expression(OwnerField(path, "noise"), port.Noise)})";
        var transient = $"clip01({parameters.Expression(OwnerField(path, "transient"), port.Transient)})";
        var balance = $"({parameters.Expression(OwnerField(path, "balance"), port.Balance)}) * ({SourcePositionWeightExpression(port, path, parameters)})";
        var reservoirDrive = ClosureReservoirDriveExpression(voiceName, node, nodePorts, port, localPressure);

        source.AppendLine($"    {prefix}_closure = clip01((0.12 - ({opening})) / 0.12);");
        source.AppendLine($"    {prefix}_release = {ProbeSignal(options, $"/debug/{voiceName}/source/{sourceName}/{node.Name}/release", $"(max(0.0, ({prefix}_closure : mem) - {prefix}_closure) : + ~ *(0.995))", 0, 1)};");
        source.AppendLine($"    {prefix}_reservoir_drive = {reservoirDrive};");
        source.AppendLine($"    {prefix}_reservoir = {ProbeSignal(options, $"/debug/{voiceName}/source/{sourceName}/{node.Name}/reservoir", $"{prefix}_reservoir_drive * {prefix}_closure : + ~ *(0.992)", 0, 2)};");
        source.AppendLine($"    {prefix}_pressure_drive = 0.50 + 1.50 * clip01(abs({localPressure}));");
        source.AppendLine($"    {prefix}_release_pressure = 0.20 + 2.80 * clip01({prefix}_reservoir);");
        source.AppendLine($"    {prefix}_noise_gate = min(clip01((0.85 - ({opening})) / 0.85), clip01(25.0 * (({opening}) - 0.04)));");
        source.AppendLine($"    {prefix}_release_gate = clip01(({opening}) / 0.8) * {prefix}_release;");
        source.AppendLine($"    {prefix}_turbulence = no.noise : fi.highpass(2, 900.0 + 2600.0 * clip01(1.0 - ({opening})));");
        source.AppendLine($"    {prefix}_sustained = {prefix}_turbulence * {noise} * {pressure} * {prefix}_pressure_drive * {prefix}_noise_gate * 0.62;");
        source.AppendLine($"    {prefix}_burst_noise = {prefix}_turbulence * {noise} * {transient} * {prefix}_pressure_drive * {prefix}_release_gate * 1.2;");
        source.AppendLine($"    {prefix}_release_pulse = {transient} * {pressure} * {prefix}_release * {prefix}_release_pressure * 0.58 * (0.8 + 0.8 * clip01(({opening}) / 0.8));");
        source.AppendLine($"    {prefix}_out = {ProbeSignal(options, $"/debug/{voiceName}/source/{sourceName}/{node.Name}/out", $"({prefix}_sustained + {prefix}_burst_noise + {prefix}_release_pulse) * {balance}", -2, 2)};");
        return $"{prefix}_out";
    }

    private static string ClosureReservoirDriveExpression(
        string voiceName,
        AcousticGraphNode node,
        IReadOnlyList<AcousticGraphPort> nodePorts,
        AcousticSourcePort sourcePort,
        string fallbackPressure)
    {
        var samePathPorts = nodePorts
            .Where(port => port.Segment.Path.Name.Equals(sourcePort.Path, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var upstream = samePathPorts
            .Where(port => !port.AtStart && port.Segment.EndPosition <= node.Position + 0.0001f)
            .OrderByDescending(port => port.Segment.StartPosition)
            .FirstOrDefault();
        var downstream = samePathPorts
            .Where(port => port.AtStart && port.Segment.StartPosition >= node.Position - 0.0001f)
            .OrderBy(port => port.Segment.EndPosition)
            .FirstOrDefault();
        return upstream is not null && downstream is not null
            ? $"max(0.0, {GraphIncoming(voiceName, upstream)} - {GraphIncoming(voiceName, downstream)})"
            : $"max(0.0, {fallbackPressure})";
    }

    private static string ContactReservoirDriveExpression(
        string voiceName,
        AcousticGraphNode node,
        IReadOnlyList<AcousticGraphPort> nodePorts,
        string fallbackPressure)
    {
        var upstream = nodePorts
            .Where(port => !port.AtStart && port.Segment.EndPosition <= node.Position + 0.0001f)
            .OrderByDescending(port => port.Segment.StartPosition)
            .FirstOrDefault();
        var downstream = nodePorts
            .Where(port => port.AtStart && port.Segment.StartPosition >= node.Position - 0.0001f)
            .OrderBy(port => port.Segment.EndPosition)
            .FirstOrDefault();
        return upstream is not null && downstream is not null
            ? $"max(0.0, {GraphIncoming(voiceName, upstream)} - {GraphIncoming(voiceName, downstream)})"
            : $"max(0.0, {fallbackPressure})";
    }

    private static string GraphIncoming(string voiceName, AcousticGraphPort port) =>
        port.AtStart
            ? $"{voiceName}_graph_in_{port.Segment.Index}_start"
            : $"{voiceName}_graph_in_{port.Segment.Index}_end";

    private static string GraphOutgoing(string voiceName, AcousticGraphPort port) =>
        port.AtStart
            ? $"{voiceName}_graph_out_{port.Segment.Index}_start"
            : $"{voiceName}_graph_out_{port.Segment.Index}_end";

    private static string GraphPortArea(string voiceName, AcousticGraphPort port) =>
        $"{voiceName}_graph_segment_area_{port.Segment.Index}";

    private static IEnumerable<string> NextStatesPlaceholder(int count) =>
        Enumerable.Range(0, count).Select(i => $"__graph_next_state_{i}__");

    private static int AcousticConnectionIndex(SynthPatch patch, AcousticConnection connection)
    {
        for (var i = 0; i < patch.AcousticConnections.Count; i++)
        {
            if (ReferenceEquals(patch.AcousticConnections[i], connection) ||
                patch.AcousticConnections[i].Name.Equals(connection.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int AreaFunctionIndex(SynthPatch patch, AreaFunction area)
    {
        for (var i = 0; i < patch.AreaFunctions.Count; i++)
        {
            if (ReferenceEquals(patch.AreaFunctions[i], area) ||
                patch.AreaFunctions[i].Name.Equals(area.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int WaveguidePathIndex(SynthPatch patch, WaveguidePath path)
    {
        for (var i = 0; i < patch.WaveguidePaths.Count; i++)
        {
            if (ReferenceEquals(patch.WaveguidePaths[i], path) ||
                patch.WaveguidePaths[i].Name.Equals(path.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int SourcePortIndex(SynthPatch patch, SourcePort port)
    {
        for (var i = 0; i < patch.SourcePorts.Count; i++)
        {
            if (ReferenceEquals(patch.SourcePorts[i], port) ||
                patch.SourcePorts[i].Name.Equals(port.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int ConstrictionContactIndex(SynthPatch patch, ConstrictionContact contact)
    {
        for (var i = 0; i < patch.ConstrictionContacts.Count; i++)
        {
            if (ReferenceEquals(patch.ConstrictionContacts[i], contact) ||
                patch.ConstrictionContacts[i].Name.Equals(contact.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int BranchPortIndex(SynthPatch patch, BranchPort branch)
    {
        for (var i = 0; i < patch.BranchPorts.Count; i++)
        {
            if (ReferenceEquals(patch.BranchPorts[i], branch) ||
                patch.BranchPorts[i].Name.Equals(branch.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int RadiationLoadIndex(SynthPatch patch, RadiationLoad load)
    {
        for (var i = 0; i < patch.RadiationLoads.Count; i++)
        {
            if (ReferenceEquals(patch.RadiationLoads[i], load) ||
                patch.RadiationLoads[i].Name.Equals(load.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int AcousticPathIndex(SynthPatch patch, AcousticPath path)
    {
        for (var i = 0; i < patch.AcousticPaths.Count; i++)
        {
            if (ReferenceEquals(patch.AcousticPaths[i], path) ||
                patch.AcousticPaths[i].Name.Equals(path.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int AcousticBranchIndex(SynthPatch patch, AcousticBranch branch)
    {
        for (var i = 0; i < patch.AcousticBranches.Count; i++)
        {
            if (ReferenceEquals(patch.AcousticBranches[i], branch) ||
                patch.AcousticBranches[i].Name.Equals(branch.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int AcousticRadiationPortIndex(SynthPatch patch, AcousticRadiationPort port)
    {
        for (var i = 0; i < patch.AcousticRadiationPorts.Count; i++)
        {
            if (ReferenceEquals(patch.AcousticRadiationPorts[i], port) ||
                patch.AcousticRadiationPorts[i].Name.Equals(port.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int AcousticTerminalIndex(SynthPatch patch, AcousticTerminal terminal)
    {
        for (var i = 0; i < patch.AcousticTerminals.Count; i++)
        {
            if (ReferenceEquals(patch.AcousticTerminals[i], terminal) ||
                patch.AcousticTerminals[i].Name.Equals(terminal.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static int AcousticSourcePortIndex(SynthPatch patch, AcousticSourcePort port)
    {
        for (var i = 0; i < patch.AcousticSourcePorts.Count; i++)
        {
            if (ReferenceEquals(patch.AcousticSourcePorts[i], port) ||
                patch.AcousticSourcePorts[i].Name.Equals(port.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private static string SafeIdentifier(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(NetStandard21Compat.IsAsciiLetterOrDigit(character) ? character : '_');
        }

        return builder.Length == 0 ? "unnamed" : builder.ToString();
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private sealed record AcousticGraphSegment(
        int Index,
        AcousticPath Path,
        AcousticGraphNode Start,
        AcousticGraphNode End,
        float StartPosition,
        float EndPosition);

    private sealed record AcousticGraphNode(
        string Name,
        string Path,
        float Position,
        IReadOnlyList<AcousticTerminal> Terminals);

    private sealed record AcousticGraphPort(AcousticGraphSegment Segment, bool AtStart);

    private sealed class ParameterMap
    {
        private readonly Dictionary<string, int> _parameterIndexes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _canonicalParameterPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ParameterBinding> _bindings = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _surfaceExpressions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _triggerIdentifiers = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _boundParameterPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _legacyBoundParameterPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dspBoundParameterPaths = new(StringComparer.OrdinalIgnoreCase);

        public ParameterMap(SynthPatch patch, List<string> warnings)
        {
            for (var i = 0; i < patch.Parameters.Count; i++)
            {
                _parameterIndexes[patch.Parameters[i].Path] = i;
                _canonicalParameterPaths[patch.Parameters[i].Path] = patch.Parameters[i].Path;
            }

            foreach (var node in patch.DspNodes)
            {
                if (node.Kind == PatchDspNodeKind.Trigger && !string.IsNullOrWhiteSpace(node.ControlPath))
                {
                    _triggerIdentifiers[node.ControlPath] = node.Name;
                }
            }

            foreach (var binding in patch.ParameterBindings)
            {
                if (!_parameterIndexes.ContainsKey(binding.ParameterPath))
                {
                    warnings.Add($"parameter binding {binding.FieldPath}: unknown parameter `{binding.ParameterPath}`");
                    continue;
                }

                _bindings[binding.FieldPath] = binding;
                _boundParameterPaths.Add(binding.ParameterPath);
                _legacyBoundParameterPaths.Add(binding.ParameterPath);
            }

            if (patch.DspNodes.Count > 0 || !string.IsNullOrWhiteSpace(patch.DspOutput))
            {
                RegisterDspReferences(patch, warnings);
            }

            foreach (var parameter in patch.Parameters)
            {
                if (!_boundParameterPaths.Contains(parameter.Path))
                {
                    warnings.Add($"parameter {parameter.Path}: declared but not bound to a patch field");
                }
            }
        }

        public bool IsBound(string fieldPath) => _bindings.ContainsKey(fieldPath);

        public bool IsDspOnlyParameter(string parameterPath) =>
            _dspBoundParameterPaths.Contains(parameterPath) && !_legacyBoundParameterPaths.Contains(parameterPath);

        public void BindSurface(string fieldPath, string expression) => _surfaceExpressions[fieldPath] = expression;

        public bool TryBindingExpression(string fieldPath, out string expression)
        {
            if (!_bindings.TryGetValue(fieldPath, out var binding))
            {
                expression = "";
                return false;
            }

            expression = BindingExpression(binding);
            return true;
        }

        public string Expression(string fieldPath, float fallback)
        {
            if (_surfaceExpressions.TryGetValue(fieldPath, out var surfaceExpression))
            {
                return surfaceExpression;
            }

            if (!_bindings.TryGetValue(fieldPath, out var binding))
            {
                return F(fallback);
            }

            return BindingExpression(binding);
        }

        public string ResolveDspExpression(string expression)
        {
            if (string.IsNullOrEmpty(expression) || !expression.Contains('@'))
            {
                return expression;
            }

            return RewriteDspReferences(expression, onUnknown: null);
        }

        private void RegisterDspReferences(SynthPatch patch, List<string> warnings)
        {
            foreach (var node in patch.DspNodes)
            {
                ScanDspReferences(node.Expression, warnings);
                if (node.Fields is not null)
                {
                    foreach (var value in node.Fields.Values)
                    {
                        ScanDspReferences(value, warnings);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(patch.DspOutput))
            {
                ScanDspReferences(patch.DspOutput, warnings);
            }
        }

        private void ScanDspReferences(string expression, List<string> warnings)
        {
            if (string.IsNullOrEmpty(expression) || !expression.Contains('@'))
            {
                return;
            }

            _ = RewriteDspReferences(
                expression,
                unknownPath => warnings.Add($"dsp expression references unknown parameter `{unknownPath}`"));
        }

        private string RewriteDspReferences(string expression, Action<string>? onUnknown)
        {
            var result = new StringBuilder(expression.Length);
            var inString = false;
            var inLineComment = false;
            var inBlockComment = false;

            for (var i = 0; i < expression.Length; i++)
            {
                var ch = expression[i];
                var next = i + 1 < expression.Length ? expression[i + 1] : '\0';

                if (inLineComment)
                {
                    result.Append(ch);
                    if (ch == '\n')
                    {
                        inLineComment = false;
                    }
                    continue;
                }

                if (inBlockComment)
                {
                    result.Append(ch);
                    if (ch == '*' && next == '/')
                    {
                        result.Append(next);
                        i++;
                        inBlockComment = false;
                    }
                    continue;
                }

                if (inString)
                {
                    result.Append(ch);
                    if (ch == '\\' && next != '\0')
                    {
                        result.Append(next);
                        i++;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (ch == '"')
                {
                    inString = true;
                    result.Append(ch);
                    continue;
                }

                if (ch == '/' && next == '/')
                {
                    inLineComment = true;
                    result.Append(ch);
                    result.Append(next);
                    i++;
                    continue;
                }

                if (ch == '/' && next == '*')
                {
                    inBlockComment = true;
                    result.Append(ch);
                    result.Append(next);
                    i++;
                    continue;
                }

                if (ch == '@' && next == '/')
                {
                    var end = i + 2;
                    while (end < expression.Length && IsPathChar(expression[end]))
                    {
                        end++;
                    }

                    while (end > i + 2 && expression[end - 1] is '.' or '-' or '/')
                    {
                        end--;
                    }

                    var path = expression[(i + 1)..end];
                    if (_parameterIndexes.TryGetValue(path, out var index))
                    {
                        var canonical = _canonicalParameterPaths[path];
                        _boundParameterPaths.Add(canonical);
                        _dspBoundParameterPaths.Add(canonical);
                        result.Append(ParameterIdentifier(index));
                        i = end - 1;
                        continue;
                    }

                    if (_triggerIdentifiers.TryGetValue(path, out var triggerId))
                    {
                        result.Append(triggerId);
                        i = end - 1;
                        continue;
                    }

                    onUnknown?.Invoke(path);
                }

                result.Append(ch);
            }

            return result.ToString();
        }

        private static bool IsPathChar(char ch) =>
            NetStandard21Compat.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-' or '/';

        private string BindingExpression(ParameterBinding binding)
        {
            var parameter = ParameterIdentifier(_parameterIndexes[binding.ParameterPath]);
            var transformed = binding.Transform switch
            {
                ParameterBindingTransform.Square => $"(({parameter}) * ({parameter}))",
                _ => parameter
            };
            return binding.Scale == 1 ? transformed : $"({F(binding.Scale)} * ({transformed}))";
        }

        public IEnumerable<string> UnboundParameterIds()
        {
            foreach (var (path, index) in _parameterIndexes)
            {
                if (!_boundParameterPaths.Contains(path))
                {
                    yield return ParameterIdentifier(index);
                }
            }
        }
    }

    private static bool UsesManualSoftclip(SynthPatch patch)
    {
        if (!string.IsNullOrEmpty(patch.DspOutput) && patch.DspOutput.Contains("softclip(", StringComparison.Ordinal))
        {
            return true;
        }

        return patch.DspNodes.Any(node => node.Expression.Contains("softclip(", StringComparison.Ordinal));
    }

    private static void EmitDspImports(StringBuilder source, SynthPatch patch)
    {
        var seenImports = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "stdfaust.lib" };
        var emittedAliases = new HashSet<string>(StringComparer.Ordinal);

        foreach (var import in patch.DspImports)
        {
            if (string.IsNullOrWhiteSpace(import.Alias))
            {
                if (seenImports.Add(import.Path))
                {
                    source.AppendLine($"import(\"{Escape(import.Path)}\");");
                }
            }
            else if (emittedAliases.Add(import.Alias))
            {
                source.AppendLine($"{import.Alias} = library(\"{Escape(import.Path)}\");");
            }
        }

        var needsStageSeq = false;
        var needsTransient = false;
        var needsSubPunch = false;
        var needsMetalModal = false;
        var needsAutoTrig = false;
        var needsEdgeTrig = false;

        foreach (var node in patch.DspNodes)
        {
            switch (node.Kind)
            {
                case PatchDspNodeKind.Trigger:
                    if (TryFieldBool(node.Fields, "auto", out var auto) && !auto)
                    {
                        needsEdgeTrig = true;
                    }
                    else
                    {
                        needsAutoTrig = true;
                    }
                    break;
                case PatchDspNodeKind.Stage:
                    needsStageSeq = true;
                    break;
                case PatchDspNodeKind.Housing:
                    needsMetalModal = true;
                    break;
                case PatchDspNodeKind.Strike:
                    var kind = FieldOrDefault(node.Fields, ["kind", "type"], "").ToLowerInvariant();
                    switch (kind)
                    {
                        case "exciter" or "steel_exciter" or "clank" or "steel" or "chassis":
                            needsMetalModal = true;
                            break;
                        case "pneumatic" or "latch" or "click" or "em_snap" or "snap" or "rail" or "arc" or "crackle":
                            needsTransient = true;
                            break;
                        case "thump" or "mech_thump" or "cannon" or "blast":
                            needsSubPunch = true;
                            break;
                    }
                    break;
            }
        }

        if (needsStageSeq) source.AppendLine("_aq_sq = library(\"stage_seq.lib\");");
        if (needsTransient) source.AppendLine("_aq_tr = library(\"transient.lib\");");
        if (needsSubPunch) source.AppendLine("_aq_sb = library(\"sub_punch.lib\");");
        if (needsMetalModal) source.AppendLine("_aq_mm = library(\"metal_modal.lib\");");
        if (needsAutoTrig) source.AppendLine("_aq_auto_trig(t) = (ba.time == 0) | (t > t');");
        if (needsEdgeTrig) source.AppendLine("_aq_edge_trig(t) = t > t';");
    }

    private static void EmitDspNodes(StringBuilder source, SynthPatch patch, ParameterMap parameters)
    {
        var tupleCounter = 0;
        var twoChannelSignals = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in patch.DspNodes)
        {
            switch (node.Kind)
            {
                case PatchDspNodeKind.Trigger:
                {
                    var auto = !TryFieldBool(node.Fields, "auto", out var a) || a;
                    var fnName = auto ? "_aq_auto_trig" : "_aq_edge_trig";
                    var path = node.ControlPath ?? "/" + node.Name;
                    source.AppendLine($"{node.Name} = {fnName}(button(\"{Escape(path)}\"));");
                    break;
                }
                case PatchDspNodeKind.Function:
                {
                    var body = parameters.ResolveDspExpression(node.Expression);
                    var signature = node.Parameters is null ? node.Name : $"{node.Name}({node.Parameters})";
                    source.AppendLine($"{signature} = {body};");
                    break;
                }
                case PatchDspNodeKind.Signal:
                {
                    var body = parameters.ResolveDspExpression(node.Expression);
                    if (string.IsNullOrEmpty(node.Parameters))
                    {
                        if (LooksLikeTwoChannelExciter(body, twoChannelSignals))
                        {
                            twoChannelSignals.Add(node.Name);
                        }
                        source.AppendLine($"{node.Name} = {body};");
                    }
                    else
                    {
                        var targets = node.Parameters.Split(',');
                        var tupleId = $"_aq_tuple_{tupleCounter++}";
                        source.AppendLine($"{tupleId} = {body};");
                        for (var t = 0; t < targets.Length; t++)
                        {
                            var sel = string.Join(", ", Enumerable.Range(0, targets.Length).Select(k => k == t ? "_" : "!"));
                            source.AppendLine($"{targets[t]} = {tupleId} : {sel};");
                        }
                    }
                    break;
                }
                case PatchDspNodeKind.Stage:
                {
                    var trigExpr = parameters.ResolveDspExpression(node.ControlPath ?? "trig");
                    var atExpr = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["at"], "0.0"));
                    source.AppendLine($"{node.Name}_trig = _aq_sq.at_s({atExpr}, {trigExpr});");
                    if (TryFieldAny(node.Fields, ["dur", "duration"], out var durRaw))
                    {
                        var durExpr = parameters.ResolveDspExpression(durRaw);
                        source.AppendLine($"{node.Name}_gate = _aq_sq.gate_s({atExpr}, {durExpr}, {trigExpr});");
                        source.AppendLine($"{node.Name}_ramp = _aq_sq.ramp_s({atExpr}, {durExpr}, {trigExpr});");
                        source.AppendLine($"{node.Name} = {node.Name}_gate;");
                    }
                    else
                    {
                        source.AppendLine($"{node.Name} = {node.Name}_trig;");
                    }
                    break;
                }
                case PatchDspNodeKind.Housing:
                {
                    var inExpr = parameters.ResolveDspExpression(node.Expression);
                    var f0Expr = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["f0", "freq", "frequency"], "160.0"));
                    var decayExpr = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["decay_ms", "decay"], "110.0"));
                    var brightExpr = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["brightness", "bright"], "0.85"));
                    var alloy = FieldOrDefault(node.Fields, ["alloy", "material"], "gunsteel").ToLowerInvariant();
                    var (decayScale, brightScale) = alloy switch
                    {
                        "titanium" => (1.15f, 1.15f),
                        "aluminum" or "aluminium" => (1.35f, 1.25f),
                        "brass" or "bronze" => (1.50f, 0.90f),
                        "damped" or "composite" => (0.65f, 0.70f),
                        _ => (1.0f, 1.0f)
                    };

                    var bankCall = decayScale == 1.0f && brightScale == 1.0f
                        ? $"_aq_mm.modal_bank({f0Expr}, {decayExpr}, {brightExpr})"
                        : $"_aq_mm.modal_bank({f0Expr}, ({decayExpr}) * {F(decayScale)}, ({brightExpr}) * {F(brightScale)})";

                    var isTwoChannel =
                        (TryFieldAny(node.Fields, ["channels", "ch"], out var chRaw) && chRaw.Trim() == "2") ||
                        (TryFieldBool(node.Fields, "contact", out var hasContact) && hasContact) ||
                        LooksLikeTwoChannelExciter(inExpr, twoChannelSignals);

                    var expr = isTwoChannel
                        ? $"({inExpr} : ({bankCall}, _) : +)"
                        : $"({inExpr} : {bankCall})";
                    if (TryFieldAny(node.Fields, ["gain"], out var gainRaw))
                    {
                        var gainExpr = parameters.ResolveDspExpression(gainRaw);
                        expr = $"({expr}) * ({gainExpr})";
                    }
                    source.AppendLine($"{node.Name} = {expr};");
                    break;
                }
                case PatchDspNodeKind.Strike:
                {
                    var kind = FieldOrDefault(node.Fields, ["kind", "type"], "clank").ToLowerInvariant();
                    var trigExpr = parameters.ResolveDspExpression(node.ControlPath ?? "trig");
                    var seedExpr = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["seed"], "101"));
                    string strikeExpr;
                    var isStereo = false;

                    switch (kind)
                    {
                        case "exciter" or "steel_exciter":
                        {
                            isStereo = true;
                            twoChannelSignals.Add(node.Name);
                            var hz = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["hz", "contact_hz", "freq", "f0"], "1800.0"));
                            strikeExpr = $"_aq_mm.strike_exciter({hz}, {seedExpr}, {trigExpr})";
                            break;
                        }
                        case "clank" or "steel" or "chassis":
                        {
                            var f0 = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["f0", "freq", "hz"], "165.0"));
                            var decayMs = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["decay_ms", "decay"], "165.0"));
                            var grit = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["grit"], "0.70"));
                            strikeExpr = $"_aq_mm.chassis_clank({f0}, {decayMs}, {grit}, {seedExpr}, {trigExpr})";
                            break;
                        }
                        case "pneumatic" or "latch" or "click":
                        {
                            var clickHz = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["click_hz", "hz", "freq"], "2250.0"));
                            var hissHz = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["hiss_hz"], "1850.0"));
                            var hissMs = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["hiss_ms", "dur_ms"], "30.0"));
                            strikeExpr = $"_aq_tr.pneumatic_click({clickHz}, {hissHz}, {hissMs}, {seedExpr}, {trigExpr})";
                            break;
                        }
                        case "em_snap" or "snap" or "rail":
                        {
                            var fHi = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["f_hi", "hi", "hz", "freq"], "3400.0"));
                            var fLo = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["f_lo", "lo"], "420.0"));
                            var snapMs = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["snap_ms", "dur_ms"], "12.0"));
                            strikeExpr = $"_aq_tr.em_snap({fHi}, {fLo}, {snapMs}, {seedExpr}, {trigExpr})";
                            break;
                        }
                        case "arc" or "crackle":
                        {
                            var density = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["density"], "0.62"));
                            var brightHz = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["brightness_hz", "hz", "freq"], "2200.0"));
                            var dur = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["dur", "dur_s", "duration"], "0.08"));
                            strikeExpr = $"_aq_tr.arc_crackle({density}, {brightHz}, {dur}, {seedExpr}, {trigExpr})";
                            break;
                        }
                        case "thump" or "mech_thump":
                        {
                            var f0 = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["f0", "freq", "hz"], "95.0"));
                            var dur = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["dur", "dur_s", "duration"], "0.085"));
                            strikeExpr = $"_aq_sb.mech_thump({f0}, {dur}, {seedExpr}, {trigExpr})";
                            break;
                        }
                        case "cannon" or "blast":
                        {
                            var fStart = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["f_start", "f0", "freq"], "142.0"));
                            var fEnd = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["f_end"], "44.0"));
                            var blastDur = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["dur", "blast_dur", "duration"], "0.25"));
                            var roarHz = parameters.ResolveDspExpression(FieldOrDefault(node.Fields, ["roar_hz", "hz"], "150.0"));
                            strikeExpr = $"_aq_sb.cannon_blast({fStart}, {fEnd}, {blastDur}, {roarHz}, {seedExpr}, {trigExpr})";
                            break;
                        }
                        default:
                            throw new ArgumentException($"Unknown strike kind `{kind}`.");
                    }

                    if (TryFieldAny(node.Fields, ["gain"], out var gainRaw))
                    {
                        var gainExpr = parameters.ResolveDspExpression(gainRaw);
                        strikeExpr = isStereo
                            ? $"({strikeExpr} : (*({gainExpr}), *({gainExpr})))"
                            : $"({strikeExpr}) * ({gainExpr})";
                    }

                    source.AppendLine($"{node.Name} = {strikeExpr};");
                    break;
                }
                case PatchDspNodeKind.FaustBlock:
                {
                    var block = parameters.ResolveDspExpression(node.Expression);
                    source.AppendLine(block);
                    break;
                }
            }
        }

        source.AppendLine();
    }

    private static void EmitDspProcess(
        StringBuilder source,
        SynthPatch patch,
        ParameterMap parameters,
        FaustExportOptions options,
        bool hostPlayback)
    {
        var currentExpr = parameters.ResolveDspExpression(patch.DspOutput!);
        var needsGain = patch.Gain != 1.0f || parameters.IsBound("/patch/gain") || hostPlayback;
        var needsSoftClip = patch.SoftClipExplicit && patch.SoftClip;
        var unbound = parameters.UnboundParameterIds().ToList();
        var needsStereoDuplicate = options.Stereo && patch.OutputChannels == 1;

        if (!needsGain && !needsSoftClip && unbound.Count == 0 && !needsStereoDuplicate)
        {
            source.AppendLine($"process = {currentExpr};");
            return;
        }

        var step = 0;
        string BindStage(string expr)
        {
            var id = $"_aq_out_{step++}";
            source.AppendLine($"{id} = {expr};");
            return id;
        }

        var currentId = BindStage(currentExpr);

        if (needsGain)
        {
            var gainExpr = parameters.Expression("/patch/gain", patch.Gain);
            if (hostPlayback)
            {
                gainExpr = $"({gainExpr}) * gain";
            }

            currentId = BindStage($"{currentId} : par(i, outputs({currentId}), *({gainExpr}))");
        }

        if (needsSoftClip)
        {
            currentId = BindStage($"{currentId} : par(i, outputs({currentId}), softclip)");
        }

        if (unbound.Count > 0)
        {
            currentId = BindStage($"{currentId} : (attach(_, 0.0 * ({string.Join(" + ", unbound)})), par(i, outputs({currentId}) - 1, _))");
        }

        source.AppendLine(needsStereoDuplicate ? $"process = {currentId} <: _,_;" : $"process = {currentId};");
    }

    private static bool LooksLikeTwoChannelExciter(string expression, HashSet<string> twoChannelSignals)
    {
        var trimmed = expression.Trim();
        if (twoChannelSignals.Contains(trimmed))
        {
            return true;
        }

        return trimmed.Contains("strike_exciter", StringComparison.Ordinal) ||
               trimmed.Contains(":> (_, _)", StringComparison.Ordinal) ||
               trimmed.Contains(":>(_,_)", StringComparison.Ordinal);
    }

    private static bool TryFieldAny(IReadOnlyDictionary<string, string>? fields, IReadOnlyList<string> keys, out string value)
    {
        if (fields is not null)
        {
            foreach (var key in keys)
            {
                if (fields.TryGetValue(key, out value!) && !string.IsNullOrWhiteSpace(value))
                {
                    return true;
                }
            }
        }

        value = "";
        return false;
    }

    private static string FieldOrDefault(IReadOnlyDictionary<string, string>? fields, IReadOnlyList<string> keys, string fallback) =>
        TryFieldAny(fields, keys, out var value) ? value : fallback;

    private static bool TryFieldBool(IReadOnlyDictionary<string, string>? fields, string key, out bool value)
    {
        if (fields is not null && fields.TryGetValue(key, out var raw))
        {
            if (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw.Equals("1", StringComparison.Ordinal) || raw.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }
            if (raw.Equals("false", StringComparison.OrdinalIgnoreCase) || raw.Equals("0", StringComparison.Ordinal) || raw.Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }
        }

        value = false;
        return false;
    }
}


