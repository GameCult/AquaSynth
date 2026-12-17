#!/usr/bin/env python3
"""Unit tests for tools/aqua-critic."""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np
import soundfile as sf
import torch

THIS_DIR = Path(__file__).resolve().parent
if str(THIS_DIR) not in sys.path:
    sys.path.insert(0, str(THIS_DIR))

import critic  # noqa: E402


def _write_wav(path: Path, samples: np.ndarray, sr: int = 48000) -> Path:
    if samples.ndim == 1:
        data = np.stack([samples, samples], axis=1)
    else:
        data = samples
    sf.write(str(path), data.astype(np.float32), sr, subtype="FLOAT")
    return path


def _metallic_shell_clink(sr: int = 48000, dur_s: float = 1.0, pitch_scale: float = 1.0) -> np.ndarray:
    t = np.arange(int(sr * dur_s), dtype=np.float32) / sr
    y = np.zeros_like(t)
    # Inharmonic brass cylinder modes + decaying bounce gaps
    modes = [(2150.0, 1.0, 0.045), (3480.0, 0.72, 0.032), (5190.0, 0.45, 0.020), (6820.0, 0.28, 0.014)]
    bounces = [(0.05, 1.0), (0.145, 0.52), (0.215, 0.28), (0.265, 0.14)]
    for onset_s, gain in bounces:
        dt = np.maximum(0.0, t - onset_s)
        mask = (t >= onset_s).astype(np.float32)
        for freq, amp, tau in modes:
            y += gain * amp * mask * np.exp(-dt / tau) * np.sin(2.0 * np.pi * freq * pitch_scale * dt)
    peak = float(np.max(np.abs(y)))
    return (0.45 * y / max(peak, 1e-6)).astype(np.float32)


class CriticTests(unittest.TestCase):
    def test_prompts_yaml_schema(self) -> None:
        data = critic.load_prompts()
        self.assertIn("families", data)
        required = {
            "shell_casing",
            "erml_laser",
            "heavy_gauss",
            "heavy_reload",
            "autocannon",
            "actuator_ui",
        }
        self.assertTrue(required.issubset(set(data["families"].keys())))
        for name, entry in data["families"].items():
            self.assertIsInstance(entry.get("target"), list, f"{name} missing target list")
            self.assertIsInstance(entry.get("foils"), list, f"{name} missing foils list")
            self.assertGreaterEqual(len(entry["target"]), 1, f"{name} has empty targets")
            self.assertGreaterEqual(len(entry["foils"]), 4, f"{name} needs >=4 foils")
            for label in entry["target"] + entry["foils"]:
                self.assertIsInstance(label, str)
                self.assertTrue(label.strip())

        fam, _ = critic.resolve_prompt_family(data, patch_path="patches/haven/rail_gauss.aqua")
        self.assertEqual(fam, "heavy_gauss")

    def test_resolve_prompt_family_fails_closed(self) -> None:
        data = critic.load_prompts()
        with self.assertRaises(ValueError):
            critic.resolve_prompt_family(data, family=None, patch_path=None)
        with self.assertRaises(ValueError):
            critic.resolve_prompt_family(data, family=None, patch_path="patches/custom/unmapped_laser.aqua")
        with self.assertRaises(ValueError):
            critic.resolve_prompt_family(data, family="nonexistent_family", patch_path="patches/haven/shell_casing.aqua")

    def test_format_summary_row_zero_ref_cos(self) -> None:
        base_res = {
            "jtfs": {"jtfs_cosine": 0.0, "jtfs_bandmatched_cosine": 0.85},
            "clap": {
                "clap_target_prob": 0.8,
                "clap_margin": 0.6,
                "clap_top_label": "target",
                "clap_top_is_target": True,
                "clap_ref_audio_cosine": 0.0,
            },
            "audiobox": {"cand": {"PQ": 7.0}, "ref": {"PQ": 6.5}},
            "aqua_ear_cand": {"fired_detectors": []},
            "gate": {"passed": False, "reasons": ["clap_ref_audio_cosine:0.0000<0.70"]},
        }
        row = critic._format_summary_row("zero_cos", base_res)
        self.assertIn("ref_cos=0.000", row)
        self.assertNotIn("ref_cos=nan", row)
        self.assertIn("jtfs_cos=0.000", row)

        none_res = dict(base_res, clap={**base_res["clap"], "clap_ref_audio_cosine": None})
        row_none = critic._format_summary_row("none_cos", none_res)
        self.assertIn("ref_cos=nan", row_none)

    def test_evaluate_gate_requires_jtfs_clap_ref_cosine_and_antifoil(self) -> None:
        clean_ear = {"info": {"sample_peak_dbfs": -6.0}, "detectors": {}}
        good = {
            "ref": "SC1.wav",
            "audio_errors": [],
            "jtfs": {"jtfs_bandmatched_cosine": 0.85},
            "clap": {
                "clap_target_prob": 0.82,
                "clap_margin": 0.64,
                "clap_top_label": "spent brass cartridge casing",
                "clap_top_is_target": True,
                "clap_ref_audio_cosine": 0.80,
            },
            "aqua_ear_cand": clean_ear,
        }
        self.assertTrue(critic.evaluate_gate(good)["passed"])

        low_jtfs = {**good, "jtfs": {"jtfs_bandmatched_cosine": 0.25}}
        g_jtfs = critic.evaluate_gate(low_jtfs)
        self.assertFalse(g_jtfs["passed"])
        self.assertTrue(any("jtfs_bandmatched_cosine" in r for r in g_jtfs["reasons"]))

        low_ref_cos = {**good, "clap": {**good["clap"], "clap_ref_audio_cosine": 0.35}}
        g_ref = critic.evaluate_gate(low_ref_cos)
        self.assertFalse(g_ref["passed"])
        self.assertTrue(any("clap_ref_audio_cosine" in r for r in g_ref["reasons"]))

        foil_win = {
            **good,
            "clap": {
                **good["clap"],
                "clap_top_is_target": False,
                "clap_top_label": "wooden xylophone",
                "clap_margin": -0.5,
            },
        }
        g_foil = critic.evaluate_gate(foil_win)
        self.assertFalse(g_foil["passed"])
        self.assertTrue(any("clap_foil_win" in r for r in g_foil["reasons"]))

    def test_fail_closed_on_nonfinite_silent_and_short_wavs(self) -> None:
        prompts = critic.load_prompts()
        with tempfile.TemporaryDirectory() as td:
            td_p = Path(td)
            ref_p = _write_wav(td_p / "ref.wav", _metallic_shell_clink())
            nan_buf = _metallic_shell_clink()
            nan_buf[100] = np.nan
            inf_buf = _metallic_shell_clink()
            inf_buf[100] = np.inf
            cases = {
                "nan": _write_wav(td_p / "nan.wav", nan_buf),
                "inf": _write_wav(td_p / "inf.wav", inf_buf),
                "zero_1s": _write_wav(td_p / "zero_1s.wav", np.zeros(48000, dtype=np.float32)),
                "near_silent": _write_wav(td_p / "near_silent.wav", np.full(48000, 1e-5, dtype=np.float32)),
                "short_10": _write_wav(td_p / "short_10.wav", np.full(10, 0.2, dtype=np.float32)),
                "empty_0": _write_wav(td_p / "empty_0.wav", np.zeros(0, dtype=np.float32)),
            }
            for name, p in cases.items():
                res = critic.evaluate_pair(
                    p, ref_p, family="shell_casing", prompts_data=prompts, use_ml=False
                )
                self.assertFalse(res["gate"]["passed"], f"{name} must fail gate")
                self.assertTrue(res["gate"]["reasons"], f"{name} must report failure reason")
                serialized = json.dumps(res, allow_nan=False)
                self.assertNotIn("NaN", serialized)

        nan_gate = critic.evaluate_gate(
            {
                "ref": "SC1.wav",
                "jtfs": {"jtfs_bandmatched_cosine": float("nan")},
                "clap": {
                    "clap_target_prob": float("nan"),
                    "clap_margin": float("nan"),
                    "clap_top_is_target": True,
                    "clap_ref_audio_cosine": float("nan"),
                },
                "aqua_ear_cand": {"info": {"sample_peak_dbfs": -100.0}, "detectors": {}},
            }
        )
        self.assertFalse(nan_gate["passed"])
        self.assertTrue(any("jtfs_nonfinite" in r for r in nan_gate["reasons"]))
        self.assertTrue(any("clap_nonfinite" in r for r in nan_gate["reasons"]))
        self.assertTrue(any("aqua_ear_silent" in r for r in nan_gate["reasons"]))

    def test_jtfs_self_zero_gain_invariance_and_ordering(self) -> None:
        sr = 48000
        ref = _metallic_shell_clink(sr=sr, dur_s=1.2, pitch_scale=1.0)
        scaled = ref * 0.25
        jittered = _metallic_shell_clink(sr=sr, dur_s=1.2, pitch_scale=1.015)

        # Wrong-rhythm + distorted square burst
        t = np.arange(int(sr * 1.2), dtype=np.float32) / sr
        wrong = np.zeros_like(t)
        for onset_s in (0.10, 0.45, 0.80):
            dt = np.maximum(0.0, t - onset_s)
            mask = (t >= onset_s).astype(np.float32)
            wrong += mask * np.exp(-dt * 8.0) * np.sign(np.sin(2.0 * np.pi * 240.0 * dt))

        m_self = critic.compute_jtfs_metrics(ref, sr, ref, sr)
        self.assertAlmostEqual(m_self["jtfs_l1"], 0.0, places=5)
        self.assertAlmostEqual(m_self["jtfs_l2"], 0.0, places=5)
        self.assertAlmostEqual(m_self["jtfs_cosine"], 1.0, places=5)

        m_scaled = critic.compute_jtfs_metrics(scaled, sr, ref, sr)
        self.assertLess(m_scaled["jtfs_l1"], 1e-4)
        self.assertGreater(m_scaled["jtfs_cosine"], 0.9999)

        m_jit = critic.compute_jtfs_metrics(jittered, sr, ref, sr)
        m_wrong = critic.compute_jtfs_metrics(wrong, sr, ref, sr)
        self.assertLess(m_jit["jtfs_l1"], m_wrong["jtfs_l1"])
        self.assertLess(m_jit["jtfs_l2"], m_wrong["jtfs_l2"])
        self.assertGreater(m_jit["jtfs_cosine"], m_wrong["jtfs_cosine"])

    def test_jtfs_bandmatched_view_ignores_above_ref_nyquist_energy(self) -> None:
        ref_sr = 8000
        cand_sr = 48000
        t_ref = np.arange(int(ref_sr * 1.0), dtype=np.float32) / ref_sr
        t_cand = np.arange(int(cand_sr * 1.0), dtype=np.float32) / cand_sr
        ref = 0.4 * np.exp(-t_ref * 12.0) * np.sin(2.0 * np.pi * 1500.0 * t_ref)
        cand_hi = (
            0.4 * np.exp(-t_cand * 12.0) * np.sin(2.0 * np.pi * 1500.0 * t_cand)
            + 0.35 * np.exp(-t_cand * 12.0) * np.sin(2.0 * np.pi * 6200.0 * t_cand)
        )
        m = critic.compute_jtfs_metrics(cand_hi.astype(np.float32), cand_sr, ref.astype(np.float32), ref_sr)
        self.assertLess(m["jtfs_bandmatched_hz"], 4000.0)
        self.assertGreater(m["jtfs_bandmatched_cosine"], m["jtfs_cosine"])
        self.assertLess(m["jtfs_bandmatched_l1"], m["jtfs_l1"])

    def test_audiobox_soundfile_tensor_adapter_avoids_torchaudio_loader(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            wav_p = _write_wav(Path(td) / "clink.wav", _metallic_shell_clink())
            item = critic.load_audiobox_item(wav_p)
            self.assertIsInstance(item["path"], torch.Tensor)
            self.assertEqual(item["path"].ndim, 2)
            self.assertEqual(item["path"].shape[0], 2)
            self.assertEqual(item["sample_rate"], 48000)

            fake_pred = mock.MagicMock()
            fake_pred.forward.return_value = [
                {"PQ": 6.1, "PC": 3.2, "CE": 4.0, "CU": 5.5},
                {"PQ": 7.0, "PC": 3.5, "CE": 4.2, "CU": 6.0},
            ]
            with mock.patch.object(critic, "_get_audiobox", return_value=fake_pred):
                res = critic.compute_audiobox_metrics(wav_p, wav_p)
            fake_pred.forward.assert_called_once()
            passed_batch = fake_pred.forward.call_args[0][0]
            self.assertEqual(len(passed_batch), 2)
            self.assertIsInstance(passed_batch[0]["path"], torch.Tensor)
            self.assertAlmostEqual(res["delta"]["PQ"], -0.9, places=3)

    def test_aqua_ear_integration_and_gate_diagnostics(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            td_p = Path(td)
            clean_p = _write_wav(td_p / "clean.wav", _metallic_shell_clink())
            clipped = np.clip(_metallic_shell_clink() * 8.0 + 0.15, -1.2, 1.2)
            bad_p = _write_wav(td_p / "bad.wav", clipped)

            clean_res = critic.evaluate_pair(clean_p, clean_p, family="shell_casing", use_ml=False)
            self.assertTrue(clean_res["gate"]["passed"])
            self.assertEqual(clean_res["aqua_ear_cand"]["info"]["sample_rate"], 48000)

            bad_res = critic.evaluate_pair(bad_p, clean_p, family="shell_casing", use_ml=False)
            self.assertFalse(bad_res["gate"]["passed"])
            reasons = " ".join(bad_res["gate"]["reasons"])
            self.assertIn("clipping_true_peak", reasons)
            self.assertIn("click_step_dc", reasons)

    @unittest.skipIf(os.environ.get("AQUA_CRITIC_NO_ML") == "1", "ML tests disabled via AQUA_CRITIC_NO_ML=1")
    def test_ml_blind_foil_rejection_and_audiobox_live(self) -> None:
        prompts = critic.load_prompts()
        with tempfile.TemporaryDirectory() as td:
            td_p = Path(td)
            foils = critic.generate_synthetic_foils(td_p / "foils")
            ping_p = _write_wav(td_p / "metallic_clink.wav", _metallic_shell_clink())

            clink_res = critic.evaluate_pair(
                ping_p, ping_p, family="shell_casing", prompts_data=prompts, use_ml=True
            )
            self.assertIsNotNone(clink_res["audiobox"])
            self.assertIn("PQ", clink_res["audiobox"]["cand"])
            self.assertAlmostEqual(clink_res["clap"]["clap_ref_audio_cosine"], 1.0, places=4)
            self.assertAlmostEqual(clink_res["jtfs"]["jtfs_bandmatched_cosine"], 1.0, places=4)

            rejected_or_lower = 0
            for name, fp in foils.items():
                f_res = critic.evaluate_pair(
                    fp, ping_p, family="shell_casing", prompts_data=prompts, use_ml=True
                )
                self.assertIn("clap_margin", f_res["clap"])
                self.assertFalse(f_res["gate"]["passed"], f"Expected foil {name} to fail gate")
                if not f_res["clap"]["clap_top_is_target"]:
                    rejected_or_lower += 1
            self.assertEqual(rejected_or_lower, 4, "Expected CLAP to reject all 4 synthetic non-metallic foils")


if __name__ == "__main__":
    unittest.main()
