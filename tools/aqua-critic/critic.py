#!/usr/bin/env python3
"""Offline audio critic for AquaSynth patches and rendered WAV cues.

Combines deterministic JTFS spectrotemporal distance (scrapl TimeFrequencyScatteringTorch),
LAION-CLAP blind target-vs-foil classification and audio cosine (transformers.ClapModel),
Meta Audiobox Aesthetics (PQ/PC/CE/CU via soundfile tensor dict), and aqua_ear signal-fact
detectors without modifying .aqua patches or duplicating Faust rendering.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import subprocess
import sys
from pathlib import Path
from typing import Any

# Bound BLAS/OpenMP threads by default so CPU JTFS/CLAP/Audiobox do not thrash shared hosts.
os.environ.setdefault("OMP_NUM_THREADS", os.environ.get("AQUA_CRITIC_THREADS", "2"))
os.environ.setdefault("OPENBLAS_NUM_THREADS", os.environ.get("AQUA_CRITIC_THREADS", "2"))
os.environ.setdefault("MKL_NUM_THREADS", os.environ.get("AQUA_CRITIC_THREADS", "2"))

import numpy as np
import scipy.signal as ss
import soundfile as sf
import torch
import torch.nn.functional as F
import yaml

torch.set_num_threads(max(1, int(os.environ.get("AQUA_CRITIC_THREADS", "2"))))

REPO_ROOT = Path(__file__).resolve().parent.parent.parent
AQUA_EAR_DIR = Path(__file__).resolve().parent.parent / "aqua-ear"
if str(AQUA_EAR_DIR) not in sys.path:
    sys.path.insert(0, str(AQUA_EAR_DIR))

import aqua_ear  # noqa: E402

DEFAULT_PROMPTS_PATH = Path(__file__).resolve().parent / "prompts.yaml"
DEFAULT_OUT_DIR = Path(__file__).resolve().parent / "out"
CLAP_MODEL_ID = "laion/larger_clap_general"
CLAP_SAMPLE_RATE = 48000
JTFS_SAMPLE_RATE = 16000
JTFS_LENGTH = 32768
MIN_AUDIO_SAMPLES = 16
SILENT_PEAK_THRESHOLD = 1e-4
JTFS_BANDMATCHED_COSINE_MIN = 0.70
CLAP_REF_AUDIO_COSINE_MIN = 0.70
HARD_DEFECT_DETECTORS = ("clipping_true_peak", "click_step_dc", "abrupt_end")

_JTFS_MODEL: Any = None
_CLAP_BUNDLE: tuple[Any, Any] | None = None
_AUDIOBOX_PREDICTOR: Any = None


def resolve_ref_root(ref_root: str | Path | None = None) -> Path | None:
    if ref_root:
        p = Path(ref_root).expanduser()
        return p if p.exists() else None
    env_root = os.environ.get("AQUASYNTH_HAVEN_REFS", "").strip()
    if env_root:
        p = Path(env_root).expanduser()
        return p if p.exists() else None
    default_home = Path.home() / "aquasynth-haven-refs"
    return default_home if default_home.exists() else None


def load_prompts(path: str | Path | None = None) -> dict[str, Any]:
    p = Path(path) if path else DEFAULT_PROMPTS_PATH
    with p.open("r", encoding="utf-8") as f:
        data = yaml.safe_load(f)
    if not isinstance(data, dict) or "families" not in data:
        raise ValueError(f"Invalid prompts YAML schema in {p}")
    return data


def resolve_prompt_family(
    prompts_data: dict[str, Any],
    family: str | None = None,
    patch_path: str | None = None,
) -> tuple[str, dict[str, list[str]]]:
    families = prompts_data["families"]
    if family is not None:
        if family in families:
            entry = families[family]
            return family, {"target": list(entry["target"]), "foils": list(entry["foils"])}
        raise ValueError(
            f"Unknown prompt family '{family}'. Known families: {sorted(families)}"
        )

    if patch_path:
        stem = Path(patch_path).stem
        if stem in families:
            entry = families[stem]
            return stem, {"target": list(entry["target"]), "foils": list(entry["foils"])}
        for fname, entry in families.items():
            if stem in entry.get("patch_aliases", []):
                return fname, {"target": list(entry["target"]), "foils": list(entry["foils"])}
        raise ValueError(
            f"Could not resolve prompt family for patch '{patch_path}' (stem '{stem}'); "
            f"pass --family explicitly. Known families: {sorted(families)}"
        )

    raise ValueError(
        f"Prompt family is required when --patch is omitted; pass --family. Known families: {sorted(families)}"
    )


def load_audio(path: str | Path) -> tuple[np.ndarray, int]:
    audio, sr = sf.read(str(path), dtype="float32", always_2d=True)
    return audio, int(sr)


def to_mono(audio: np.ndarray) -> np.ndarray:
    if audio.ndim == 1:
        return audio.astype(np.float32, copy=False)
    return audio.mean(axis=1).astype(np.float32)


def resample_mono(mono: np.ndarray, src_sr: int, dst_sr: int) -> np.ndarray:
    if src_sr == dst_sr or len(mono) == 0:
        return mono.astype(np.float32, copy=False)
    g = math.gcd(int(src_sr), int(dst_sr))
    up = int(dst_sr) // g
    down = int(src_sr) // g
    return ss.resample_poly(mono, up, down).astype(np.float32)


def load_audiobox_item(path: str | Path) -> dict[str, Any]:
    audio, sr = load_audio(path)
    tensor = torch.from_numpy(audio.T.copy()).float()
    return {"path": tensor, "sample_rate": int(sr)}


def _get_jtfs() -> Any:
    global _JTFS_MODEL
    if _JTFS_MODEL is None:
        from scrapl.kymatio.kymatio.scattering1d.frontend.torch_frontend import (
            TimeFrequencyScatteringTorch,
        )

        _JTFS_MODEL = TimeFrequencyScatteringTorch(
            shape=(JTFS_LENGTH,),
            J=10,
            Q=(8, 1),
            J_fr=4,
            Q_fr=1,
            T=2**10,
            F=2**2,
        )
    return _JTFS_MODEL


def _prep_jtfs_tensor(
    mono: np.ndarray,
    src_sr: int,
    bandlimit_hz: float | None = None,
) -> torch.Tensor:
    y = resample_mono(mono, src_sr, JTFS_SAMPLE_RATE)
    if bandlimit_hz is not None and 20.0 < bandlimit_hz < 0.48 * JTFS_SAMPLE_RATE and len(y) > 32:
        sos = ss.butter(6, bandlimit_hz, btype="low", fs=JTFS_SAMPLE_RATE, output="sos")
        y = ss.sosfiltfilt(sos, y).astype(np.float32)

    if len(y) >= JTFS_LENGTH:
        y = y[:JTFS_LENGTH]
    else:
        y = np.pad(y, (0, JTFS_LENGTH - len(y)), mode="constant")

    rms = float(np.sqrt(np.mean(y * y)))
    if rms > 1e-8:
        y = y / rms
    return torch.from_numpy(y.astype(np.float32, copy=False)).unsqueeze(0)


def compute_jtfs_metrics(
    cand_mono: np.ndarray,
    cand_sr: int,
    ref_mono: np.ndarray,
    ref_sr: int,
) -> dict[str, float]:
    jtfs = _get_jtfs()

    def _pair_stats(tc: torch.Tensor, tr: torch.Tensor) -> tuple[float, float, float]:
        with torch.no_grad():
            jc = jtfs(tc).reshape(-1)
            jr = jtfs(tr).reshape(-1)
            l1 = float((torch.sum(torch.abs(jc - jr)) / (torch.sum(torch.abs(jr)) + 1e-8)).item())
            l2 = float(
                (torch.linalg.vector_norm(jc - jr) / (torch.linalg.vector_norm(jr) + 1e-8)).item()
            )
            cos = float(F.cosine_similarity(jc.unsqueeze(0), jr.unsqueeze(0)).item())
        return round(l1, 6), round(l2, 6), round(cos, 6)

    tc_full = _prep_jtfs_tensor(cand_mono, cand_sr)
    tr_full = _prep_jtfs_tensor(ref_mono, ref_sr)
    l1, l2, cos = _pair_stats(tc_full, tr_full)

    band_hz = round(float(min(cand_sr, ref_sr, JTFS_SAMPLE_RATE) * 0.45), 1)
    tc_band = _prep_jtfs_tensor(cand_mono, cand_sr, bandlimit_hz=band_hz)
    tr_band = _prep_jtfs_tensor(ref_mono, ref_sr, bandlimit_hz=band_hz)
    b_l1, b_l2, b_cos = _pair_stats(tc_band, tr_band)

    return {
        "jtfs_l1": l1,
        "jtfs_l2": l2,
        "jtfs_cosine": cos,
        "jtfs_bandmatched_hz": band_hz,
        "jtfs_bandmatched_l1": b_l1,
        "jtfs_bandmatched_l2": b_l2,
        "jtfs_bandmatched_cosine": b_cos,
    }


def _get_clap() -> tuple[Any, Any]:
    global _CLAP_BUNDLE
    if _CLAP_BUNDLE is None:
        from transformers import ClapModel, ClapProcessor

        proc = ClapProcessor.from_pretrained(CLAP_MODEL_ID)
        model = ClapModel.from_pretrained(CLAP_MODEL_ID)
        model.eval()
        _CLAP_BUNDLE = (proc, model)
    return _CLAP_BUNDLE


def compute_clap_metrics(
    cand_mono: np.ndarray,
    cand_sr: int,
    prompt_bank: dict[str, list[str]],
    ref_mono: np.ndarray | None = None,
    ref_sr: int | None = None,
) -> dict[str, Any]:
    proc, model = _get_clap()
    targets = list(prompt_bank["target"])
    foils = list(prompt_bank["foils"])
    labels = targets + foils

    cand_48k = resample_mono(cand_mono, cand_sr, CLAP_SAMPLE_RATE)
    inputs = proc(
        text=labels,
        audio=[cand_48k],
        sampling_rate=CLAP_SAMPLE_RATE,
        return_tensors="pt",
        padding=True,
    )
    with torch.no_grad():
        out = model(**inputs)
        logits = out.logits_per_audio[0]
        probs = torch.softmax(logits, dim=0)
        cand_emb = F.normalize(out.audio_embeds[0], dim=-1)

        ref_cos: float | None = None
        if ref_mono is not None and ref_sr is not None:
            ref_48k = resample_mono(ref_mono, ref_sr, CLAP_SAMPLE_RATE)
            ref_inputs = proc(
                audio=[ref_48k],
                sampling_rate=CLAP_SAMPLE_RATE,
                return_tensors="pt",
                padding=True,
            )
            ref_feat = model.get_audio_features(input_features=ref_inputs["input_features"])
            ref_vec = ref_feat.pooler_output[0] if hasattr(ref_feat, "pooler_output") else ref_feat[0]
            ref_emb = F.normalize(ref_vec, dim=-1)
            ref_cos = round(float(torch.dot(cand_emb, ref_emb).item()), 6)

    target_prob = float(probs[: len(targets)].sum().item())
    foil_probs = {
        foils[i]: round(float(probs[len(targets) + i].item()), 6) for i in range(len(foils))
    }
    best_foil_prob = max(foil_probs.values()) if foil_probs else 0.0
    top_idx = int(torch.argmax(probs).item())

    return {
        "clap_target_prob": round(target_prob, 6),
        "clap_best_foil_prob": round(best_foil_prob, 6),
        "clap_margin": round(target_prob - best_foil_prob, 6),
        "clap_top_label": labels[top_idx],
        "clap_top_is_target": top_idx < len(targets),
        "clap_ref_audio_cosine": ref_cos,
        "clap_foil_probs": foil_probs,
    }


def _get_audiobox() -> Any:
    global _AUDIOBOX_PREDICTOR
    if _AUDIOBOX_PREDICTOR is None:
        from audiobox_aesthetics.infer import initialize_predictor

        _AUDIOBOX_PREDICTOR = initialize_predictor()
    return _AUDIOBOX_PREDICTOR


def compute_audiobox_metrics(
    cand_path: str | Path,
    ref_path: str | Path | None = None,
) -> dict[str, Any]:
    aes = _get_audiobox()
    items = [load_audiobox_item(cand_path)]
    if ref_path is not None:
        items.append(load_audiobox_item(ref_path))
    preds = aes.forward(items)
    axes = ("PQ", "PC", "CE", "CU")
    cand_scores = {ax: round(float(preds[0][ax]), 4) for ax in axes}
    result: dict[str, Any] = {"cand": cand_scores, "ref": None, "delta": None}
    if ref_path is not None and len(preds) > 1:
        ref_scores = {ax: round(float(preds[1][ax]), 4) for ax in axes}
        result["ref"] = ref_scores
        result["delta"] = {ax: round(cand_scores[ax] - ref_scores[ax], 4) for ax in axes}
    return result


def compute_aqua_ear_facts(path: str | Path) -> dict[str, Any]:
    report, _, _, _ = aqua_ear.analyze(str(path))
    detectors = {
        d["name"]: {"fired": bool(d["fired"]), "verdict": d["verdict"]}
        for d in report["detectors"]
    }
    fired = [name for name, d in detectors.items() if d["fired"]]
    return {
        "info": report["info"],
        "onset_count": len(report["onsets"]),
        "onset_hf_count": len(report["onsets_hf"]),
        "fired_detectors": fired,
        "detectors": detectors,
    }


def _finite_float(val: Any) -> float | None:
    if val is None or isinstance(val, bool):
        return None
    try:
        fval = float(val)
    except (TypeError, ValueError):
        return None
    return fval if math.isfinite(fval) else None


def _validate_audio_buffer(mono: np.ndarray, role: str) -> list[str]:
    n = int(len(mono))
    if n == 0:
        return [f"audio_empty:{role}"]
    if n < MIN_AUDIO_SAMPLES:
        return [f"audio_too_short:{role}:{n}<{MIN_AUDIO_SAMPLES}"]
    if not bool(np.all(np.isfinite(mono))):
        return [f"audio_nonfinite:{role}"]
    peak = float(np.max(np.abs(mono)))
    if peak < SILENT_PEAK_THRESHOLD:
        return [f"audio_silent:{role}:peak={peak:.2e}<{SILENT_PEAK_THRESHOLD:.0e}"]
    return []


def evaluate_gate(result: dict[str, Any]) -> dict[str, Any]:
    reasons: list[str] = []
    for err in result.get("audio_errors") or []:
        reasons.append(str(err))

    has_ref = result.get("ref") is not None
    jtfs = result.get("jtfs")
    if jtfs is not None:
        band_cos = _finite_float(jtfs.get("jtfs_bandmatched_cosine"))
        if band_cos is None:
            reasons.append("jtfs_nonfinite:jtfs_bandmatched_cosine")
        elif band_cos < JTFS_BANDMATCHED_COSINE_MIN:
            reasons.append(
                f"jtfs_bandmatched_cosine:{band_cos:.4f}<{JTFS_BANDMATCHED_COSINE_MIN:.2f}"
            )
    elif has_ref and not reasons:
        reasons.append("jtfs_missing_with_ref")

    clap = result.get("clap")
    if clap is not None:
        margin = _finite_float(clap.get("clap_margin"))
        target_prob = _finite_float(clap.get("clap_target_prob"))
        if margin is None or target_prob is None:
            reasons.append("clap_nonfinite")
        else:
            if not clap.get("clap_top_is_target"):
                reasons.append(f"clap_foil_win:{clap.get('clap_top_label', '')}")
            if margin <= 0.0:
                reasons.append(f"clap_nonpositive_margin:{margin:+.4f}")
        if has_ref or clap.get("clap_ref_audio_cosine") is not None:
            ref_cos = _finite_float(clap.get("clap_ref_audio_cosine"))
            if ref_cos is None:
                reasons.append("clap_ref_audio_cosine_missing_or_nonfinite")
            elif ref_cos < CLAP_REF_AUDIO_COSINE_MIN:
                reasons.append(
                    f"clap_ref_audio_cosine:{ref_cos:.4f}<{CLAP_REF_AUDIO_COSINE_MIN:.2f}"
                )

    ear = result.get("aqua_ear_cand") or {}
    info = ear.get("info") or {}
    peak_dbfs = info.get("sample_peak_dbfs")
    if peak_dbfs is not None:
        p_val = _finite_float(peak_dbfs)
        if p_val is None or p_val < -80.0:
            reasons.append(f"aqua_ear_silent_or_nonfinite_peak:{peak_dbfs}")
    dets = ear.get("detectors") or {}
    for name in HARD_DEFECT_DETECTORS:
        if dets.get(name, {}).get("fired"):
            reasons.append(f"aqua_ear:{name}")

    if not result.get("audio_errors") and jtfs is None and clap is None and not ear:
        reasons.append("no_metrics_evaluated")

    return {"passed": len(reasons) == 0, "reasons": reasons}


def evaluate_pair(
    cand_path: str | Path,
    ref_path: str | Path | None = None,
    family: str | None = None,
    patch_path: str | None = None,
    prompts_data: dict[str, Any] | None = None,
    use_ml: bool = True,
) -> dict[str, Any]:
    cand_p = Path(cand_path)
    ref_p = Path(ref_path) if ref_path is not None else None
    if not cand_p.exists():
        raise FileNotFoundError(f"Candidate WAV not found: {cand_p}")
    if ref_p is not None and not ref_p.exists():
        raise FileNotFoundError(f"Reference WAV not found: {ref_p}")

    prompts = prompts_data if prompts_data is not None else load_prompts()
    resolved_family, prompt_bank = resolve_prompt_family(
        prompts, family=family, patch_path=patch_path
    )

    cand_audio, cand_sr = load_audio(cand_p)
    cand_mono = to_mono(cand_audio)
    audio_errors = _validate_audio_buffer(cand_mono, "cand")

    ref_mono: np.ndarray | None = None
    ref_sr: int | None = None
    if ref_p is not None:
        ref_audio, ref_sr = load_audio(ref_p)
        ref_mono = to_mono(ref_audio)
        audio_errors.extend(_validate_audio_buffer(ref_mono, "ref"))

    if audio_errors:
        result: dict[str, Any] = {
            "cand": str(cand_p),
            "ref": str(ref_p) if ref_p is not None else None,
            "family": resolved_family,
            "audio_errors": audio_errors,
            "jtfs": None,
            "clap": None,
            "audiobox": None,
            "aqua_ear_cand": None,
            "aqua_ear_ref": None,
        }
        result["gate"] = evaluate_gate(result)
        return result

    jtfs_metrics = (
        compute_jtfs_metrics(cand_mono, cand_sr, ref_mono, ref_sr)
        if ref_mono is not None and ref_sr is not None
        else None
    )
    clap_metrics = (
        compute_clap_metrics(cand_mono, cand_sr, prompt_bank, ref_mono, ref_sr)
        if use_ml
        else None
    )
    audiobox_metrics = compute_audiobox_metrics(cand_p, ref_p) if use_ml else None
    ear_cand = compute_aqua_ear_facts(cand_p)
    ear_ref = compute_aqua_ear_facts(ref_p) if ref_p is not None else None

    result = {
        "cand": str(cand_p),
        "ref": str(ref_p) if ref_p is not None else None,
        "family": resolved_family,
        "audio_errors": [],
        "jtfs": jtfs_metrics,
        "clap": clap_metrics,
        "audiobox": audiobox_metrics,
        "aqua_ear_cand": ear_cand,
        "aqua_ear_ref": ear_ref,
    }
    result["gate"] = evaluate_gate(result)
    return result


def find_render_command(
    repo_root: Path = REPO_ROOT,
    render_bin: str | Path | None = None,
) -> list[str]:
    if render_bin:
        return [str(Path(render_bin))]
    bin_dir = repo_root / "tools" / "FaustNativeRender" / "bin" / "Release"
    if bin_dir.exists():
        # Prefer `dotnet <dll>` so DOTNET_ROOT mismatch does not break apphost launch.
        for candidate in sorted(bin_dir.glob("net*/FaustNativeRender.dll")):
            if candidate.is_file():
                return ["dotnet", str(candidate)]
        exe_name = "FaustNativeRender.exe" if os.name == "nt" else "FaustNativeRender"
        for candidate in sorted(bin_dir.glob(f"net*/{exe_name}")):
            if candidate.is_file():
                return [str(candidate)]
    csproj = repo_root / "tools" / "FaustNativeRender" / "FaustNativeRender.csproj"
    return [
        "dotnet",
        "run",
        "--project",
        str(csproj),
        "-c",
        "Release",
        "--no-build",
        "--",
    ]


def render_manifest_entry(
    entry: dict[str, Any],
    out_wav: Path,
    repo_root: Path = REPO_ROOT,
    render_bin: str | Path | None = None,
) -> Path:
    patch_path = repo_root / entry["patch"]
    duration_s = entry.get("duration_s", "auto")
    params = entry.get("params") or {}
    out_wav.parent.mkdir(parents=True, exist_ok=True)
    cmd = find_render_command(repo_root, render_bin=render_bin) + [
        str(patch_path),
        str(out_wav),
        str(duration_s),
        "--stereo",
        *[f"{k}={v}" for k, v in params.items()],
    ]
    proc = subprocess.run(cmd, cwd=str(repo_root), capture_output=True, text=True)
    if proc.returncode != 0:
        raise RuntimeError(
            f"FaustNativeRender failed ({proc.returncode}) for {entry['wav']}: {proc.stderr.strip()}"
        )
    return out_wav


def _fmt_float(val: Any, spec: str) -> str:
    fval = _finite_float(val)
    return "nan" if fval is None else format(fval, spec)


def _format_summary_row(label: str, res: dict[str, Any]) -> str:
    jtfs = res.get("jtfs") or {}
    clap = res.get("clap") or {}
    ab = (res.get("audiobox") or {}).get("cand") or {}
    ab_ref = (res.get("audiobox") or {}).get("ref") or {}
    ear = res.get("aqua_ear_cand") or {}
    fired = ",".join(ear.get("fired_detectors") or []) or "-"
    gate = "PASS" if res.get("gate", {}).get("passed") else "FAIL"
    return (
        f"{label:<28} "
        f"gate={gate:<4} "
        f"jtfs_cos={_fmt_float(jtfs.get('jtfs_cosine'), '.3f')} "
        f"band_cos={_fmt_float(jtfs.get('jtfs_bandmatched_cosine'), '.3f')} "
        f"clap_p={_fmt_float(clap.get('clap_target_prob'), '.3f')} "
        f"margin={_fmt_float(clap.get('clap_margin'), '+.3f')} "
        f"ref_cos={_fmt_float(clap.get('clap_ref_audio_cosine'), '.3f')} "
        f"PQ={_fmt_float(ab.get('PQ'), '.2f')}(ref:{_fmt_float(ab_ref.get('PQ'), '.2f')}) "
        f"top={clap.get('clap_top_label', '')[:28]:<28} "
        f"ear=[{fired}]"
    )


def generate_synthetic_foils(out_dir: Path, sr: int = 48000) -> dict[str, Path]:
    """Generate deterministic non-shell-casing foil WAVs for calibration sanity."""
    out_dir.mkdir(parents=True, exist_ok=True)
    n = int(sr * 1.2)
    t = np.arange(n, dtype=np.float32) / sr
    foils: dict[str, np.ndarray] = {}

    # 1. Wooden xylophone / marimba notes (harmonic 1:4 ratio + fast mallet decay)
    xylo = np.zeros(n, dtype=np.float32)
    for onset_s, f0 in [(0.06, 523.25), (0.34, 659.25), (0.62, 783.99)]:
        dt = np.maximum(0.0, t - onset_s)
        mask = (t >= onset_s).astype(np.float32)
        env = mask * np.exp(-dt * 12.0) * (1.0 - np.exp(-dt * 600.0))
        xylo += 0.45 * env * (np.sin(2 * np.pi * f0 * dt) + 0.25 * np.sin(2 * np.pi * 4.0 * f0 * dt))
    foils["foil_xylophone"] = np.clip(xylo, -0.9, 0.9)

    # 2. Bongo / hand-drum membrane hits (low pitched pitch-drop thump)
    bongo = np.zeros(n, dtype=np.float32)
    for onset_s, f0 in [(0.06, 190.0), (0.28, 240.0), (0.50, 195.0), (0.72, 245.0)]:
        dt = np.maximum(0.0, t - onset_s)
        mask = (t >= onset_s).astype(np.float32)
        phase = 2 * np.pi * (f0 * dt + 90.0 * (1.0 - np.exp(-dt * 35.0)) / 35.0)
        env = mask * np.exp(-dt * 14.0) * (1.0 - np.exp(-dt * 800.0))
        bongo += 0.55 * env * np.sin(phase)
    foils["foil_bongo"] = np.clip(bongo, -0.9, 0.9)

    # 3. 8-bit chiptune square-wave arpeggio
    chip = np.zeros(n, dtype=np.float32)
    for idx, f0 in enumerate([440.0, 554.37, 659.25, 880.0]):
        s0, s1 = int((0.05 + idx * 0.14) * sr), int((0.17 + idx * 0.14) * sr)
        seg_t = np.arange(s1 - s0, dtype=np.float32) / sr
        sq = np.sign(np.sin(2 * np.pi * f0 * seg_t)).astype(np.float32)
        chip[s0:s1] = 0.25 * sq * np.exp(-seg_t * 6.0)
    foils["foil_8bit"] = chip

    # 4. Gravel footsteps (two-part heel strike + longer granular scuff cadence)
    rng = np.random.default_rng(42)
    steps = np.zeros(n, dtype=np.float32)
    sos_lo = ss.butter(3, [90.0, 900.0], btype="band", fs=sr, output="sos")
    sos_scuff = ss.butter(3, [400.0, 3200.0], btype="band", fs=sr, output="sos")
    for onset_s in (0.08, 0.56):
        dt = np.maximum(0.0, t - onset_s)
        heel = (t >= onset_s).astype(np.float32) * np.exp(-dt * 18.0) * (1.0 - np.exp(-dt * 120.0))
        dt_toe = np.maximum(0.0, t - (onset_s + 0.08))
        scuff = (t >= (onset_s + 0.08)).astype(np.float32) * np.exp(-dt_toe * 10.0) * (1.0 - np.exp(-dt_toe * 45.0))
        grit = rng.normal(0.0, 1.0, n).astype(np.float32)
        steps += ss.sosfiltfilt(sos_lo, grit * heel).astype(np.float32) * 0.65
        steps += ss.sosfiltfilt(sos_scuff, grit * scuff).astype(np.float32) * 0.30
    foils["foil_footsteps"] = np.clip(steps, -0.9, 0.9)

    paths: dict[str, Path] = {}
    for name, wav in foils.items():
        p = out_dir / f"{name}.wav"
        stereo = np.stack([wav, wav], axis=1)
        sf.write(str(p), stereo, sr, subtype="FLOAT")
        paths[name] = p
    return paths


def run_batch(args: argparse.Namespace) -> int:
    manifest_path = Path(args.manifest)
    with manifest_path.open("r", encoding="utf-8") as f:
        manifest = yaml.safe_load(f)
    ref_root = resolve_ref_root(args.ref_root)
    out_dir = Path(args.out_dir)
    render_dir = out_dir / "renders"
    prompts = load_prompts(args.prompts)
    results = []

    for entry in manifest.get("entries", []):
        wav_name = entry["wav"]
        patch_rel = entry["patch"]
        if args.patch_filter and args.patch_filter not in patch_rel:
            continue
        if args.wav_filter and args.wav_filter not in wav_name:
            continue

        cand_wav = render_dir / wav_name
        if not args.skip_render:
            render_manifest_entry(entry, cand_wav, REPO_ROOT, render_bin=args.render_bin)
        ref_wav = (ref_root / wav_name) if ref_root is not None else None
        if ref_wav is not None and not ref_wav.exists():
            ref_wav = None

        res = evaluate_pair(
            cand_wav,
            ref_wav,
            family=args.family,
            patch_path=patch_rel,
            prompts_data=prompts,
            use_ml=not args.no_ml,
        )
        res["wav"] = wav_name
        res["patch"] = patch_rel
        results.append(res)
        print(_format_summary_row(wav_name, res))

    out_dir.mkdir(parents=True, exist_ok=True)
    out_json = out_dir / "batch.json"
    out_json.write_text(
        json.dumps({"manifest": str(manifest_path), "results": results}, indent=2, allow_nan=False),
        encoding="utf-8",
    )
    print(f"Wrote {len(results)} cue evaluations to {out_json}")
    return 0


def run_calibrate(args: argparse.Namespace) -> int:
    ref_root = resolve_ref_root(args.ref_root)
    if ref_root is None:
        raise FileNotFoundError(
            "Haven reference root not found. Pass --ref-root or set AQUASYNTH_HAVEN_REFS."
        )
    out_dir = Path(args.out_dir)
    render_dir = out_dir / "renders"
    foils_dir = out_dir / "foils"
    prompts = load_prompts(args.prompts)

    reloads_manifest = yaml.safe_load(
        (REPO_ROOT / "patches/haven/haven_reloads_actuators_ui.yaml").read_text(encoding="utf-8")
    )
    lasers_manifest = yaml.safe_load(
        (REPO_ROOT / "patches/haven/haven_energy_lasers.yaml").read_text(encoding="utf-8")
    )
    gauss_manifest = yaml.safe_load(
        (REPO_ROOT / "patches/haven/haven_gauss_rail.yaml").read_text(encoding="utf-8")
    )

    sc_entries = [
        e for e in reloads_manifest["entries"] if e["patch"].endswith("shell_casing.aqua")
    ]
    spot_specs = [
        ("erml_laser", next(e for e in lasers_manifest["entries"] if e["patch"].endswith("erml_laser.aqua"))),
        ("heavy_gauss", next(e for e in gauss_manifest["entries"] if e["patch"].endswith("heavy_gauss.aqua"))),
        ("heavy_reload", next(e for e in reloads_manifest["entries"] if e["patch"].endswith("heavy_reload.aqua"))),
    ]

    ref_results = []
    cross_results = []
    cand_results = []
    spot_results = []
    foil_results = []

    print("=== Haven Reference SC1..SC9 (self-reference) ===")
    for e in sc_entries:
        ref_wav = ref_root / e["wav"]
        res = evaluate_pair(ref_wav, ref_wav, family="shell_casing", prompts_data=prompts, use_ml=not args.no_ml)
        res["wav"] = e["wav"]
        ref_results.append(res)
        print(_format_summary_row(f"REF:{e['wav']}", res))

    print("\n=== Haven Reference SC2..SC9 vs SC1.wav (cross-cue) ===")
    sc1_ref = ref_root / "SC1.wav"
    for e in sc_entries[1:]:
        ref_wav = ref_root / e["wav"]
        res = evaluate_pair(ref_wav, sc1_ref, family="shell_casing", prompts_data=prompts, use_ml=not args.no_ml)
        res["wav"] = e["wav"]
        cross_results.append(res)
        print(_format_summary_row(f"XREF:{e['wav']}", res))

    print("\n=== Rendered 59aa45d shell_casing.aqua SC1..SC9 vs Haven Refs ===")
    for e in sc_entries:
        cand_wav = render_dir / e["wav"]
        if not args.skip_render:
            render_manifest_entry(e, cand_wav, REPO_ROOT, render_bin=args.render_bin)
        ref_wav = ref_root / e["wav"]
        res = evaluate_pair(
            cand_wav,
            ref_wav,
            family="shell_casing",
            patch_path=e["patch"],
            prompts_data=prompts,
            use_ml=not args.no_ml,
        )
        res["wav"] = e["wav"]
        cand_results.append(res)
        print(_format_summary_row(f"59aa45d:{e['wav']}", res))

    print("\n=== Spot Haven Patches (erml_laser, heavy_gauss, heavy_reload) ===")
    for label, e in spot_specs:
        cand_wav = render_dir / e["wav"]
        if not args.skip_render:
            render_manifest_entry(e, cand_wav, REPO_ROOT, render_bin=args.render_bin)
        ref_wav = ref_root / e["wav"]
        res = evaluate_pair(
            cand_wav,
            ref_wav,
            patch_path=e["patch"],
            prompts_data=prompts,
            use_ml=not args.no_ml,
        )
        res["wav"] = e["wav"]
        res["spot"] = label
        spot_results.append(res)
        print(_format_summary_row(f"SPOT:{label}", res))

    print("\n=== Synthetic Adversarial Foils vs SC1.wav (shell_casing prompts) ===")
    foil_paths = generate_synthetic_foils(foils_dir)
    sc1_ref = ref_root / "SC1.wav"
    for name, fpath in foil_paths.items():
        res = evaluate_pair(
            fpath,
            sc1_ref,
            family="shell_casing",
            prompts_data=prompts,
            use_ml=not args.no_ml,
        )
        res["foil"] = name
        foil_results.append(res)
        print(_format_summary_row(name, res))

    payload = {
        "haven_refs_sc": ref_results,
        "haven_refs_cross_sc1": cross_results,
        "baseline_59aa45d_sc": cand_results,
        "spot_patches": spot_results,
        "synthetic_foils": foil_results,
    }
    out_dir.mkdir(parents=True, exist_ok=True)
    out_json = out_dir / "calibration.json"
    out_json.write_text(json.dumps(payload, indent=2, allow_nan=False), encoding="utf-8")
    print(f"\nSaved full calibration report to {out_json}")
    return 0


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="AquaSynth offline audio critic (JTFS + CLAP + Audiobox + aqua-ear)")
    sub = p.add_subparsers(dest="cmd", required=True)

    ev = sub.add_parser("evaluate", help="Evaluate one candidate WAV against an optional reference WAV")
    ev.add_argument("--cand", required=True, help="Candidate WAV path")
    ev.add_argument("--ref", default=None, help="Reference WAV path")
    ev.add_argument("--family", default=None, help="Prompt bank family in prompts.yaml")
    ev.add_argument("--patch", default=None, help="Patch path or stem used to resolve prompt family")
    ev.add_argument("--prompts", default=str(DEFAULT_PROMPTS_PATH), help="Path to prompts.yaml")
    ev.add_argument("--out", default=None, help="Write JSON result to this file")
    ev.add_argument("--no-ml", action="store_true", help="Skip CLAP and Audiobox (JTFS + aqua_ear only)")

    ba = sub.add_parser("batch", help="Render and evaluate entries from a Haven YAML manifest")
    ba.add_argument("--manifest", required=True, help="Path to Haven YAML manifest")
    ba.add_argument("--ref-root", default=None, help="Reference WAV root dir (or AQUASYNTH_HAVEN_REFS)")
    ba.add_argument("--family", default=None, help="Override prompt bank family")
    ba.add_argument("--patch-filter", default=None, help="Filter entries whose patch path contains substring")
    ba.add_argument("--wav-filter", default=None, help="Filter entries whose wav name contains substring")
    ba.add_argument("--prompts", default=str(DEFAULT_PROMPTS_PATH), help="Path to prompts.yaml")
    ba.add_argument("--out-dir", default=str(DEFAULT_OUT_DIR), help="Output directory for renders and batch.json")
    ba.add_argument("--render-bin", default=None, help="Path to compiled FaustNativeRender executable")
    ba.add_argument("--skip-render", action="store_true", help="Reuse already rendered WAVs under out-dir/renders")
    ba.add_argument("--no-ml", action="store_true", help="Skip CLAP and Audiobox")

    ca = sub.add_parser("calibrate", help="Run baseline calibration across Haven SC1..SC9, 59aa45d renders, spot patches, and synthetic foils")
    ca.add_argument("--ref-root", default=None, help="Reference WAV root dir (or AQUASYNTH_HAVEN_REFS)")
    ca.add_argument("--prompts", default=str(DEFAULT_PROMPTS_PATH), help="Path to prompts.yaml")
    ca.add_argument("--out-dir", default=str(DEFAULT_OUT_DIR), help="Output directory for renders, foils, and calibration.json")
    ca.add_argument("--render-bin", default=None, help="Path to compiled FaustNativeRender executable")
    ca.add_argument("--skip-render", action="store_true", help="Reuse already rendered WAVs under out-dir/renders")
    ca.add_argument("--no-ml", action="store_true", help="Skip CLAP and Audiobox")
    return p


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if args.cmd == "evaluate":
        prompts = load_prompts(args.prompts)
        res = evaluate_pair(
            args.cand,
            args.ref,
            family=args.family,
            patch_path=args.patch,
            prompts_data=prompts,
            use_ml=not args.no_ml,
        )
        print(_format_summary_row(Path(args.cand).name, res))
        if args.out:
            out_p = Path(args.out)
            out_p.parent.mkdir(parents=True, exist_ok=True)
            out_p.write_text(json.dumps(res, indent=2, allow_nan=False), encoding="utf-8")
        else:
            print(json.dumps(res, indent=2, allow_nan=False))
        return 0
    if args.cmd == "batch":
        return run_batch(args)
    if args.cmd == "calibrate":
        return run_calibrate(args)
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
