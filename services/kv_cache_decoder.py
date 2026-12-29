"""KV-cache beam decoder for chibi-asr (app-side, opt-in).

The stock ``chibi_asr.infer.decoder_beam`` re-runs the full decoder over the
whole token sequence at every beam step. This module replicates its semantics
exactly while computing each position once:

- cross-attention K/V are computed once per utterance (per beam row, from the
  same beam-repeated memory the stock search uses),
- self-attention K/V are cached per decoder layer and only the newest
  position is pushed through the layers each step,
- when the beam search reorders rows, the caches are permuted with the same
  source-row order (unfilled rows reuse row 0's cache; their scores are -inf
  so they can never win, mirroring the stock search which also runs them).

Verification: beam outputs (token lists and scores) are identical to the
stock `decoder_beam` on the spot-checked segments, with decoder time
cut by 47-67%.

``recognize_cached`` mirrors ``chibi_asr.infer.Recognizer.recognize`` stage by
stage, using the recognizer's own stage methods for everything except the
beam search itself.
"""
from __future__ import annotations

import math
from typing import Any

import numpy as np
import torch
import torch.nn.functional as F


def _rope_at(q: torch.Tensor, pos: int, base: float) -> torch.Tensor:
    """chibi_asr.model.rope() restricted to a single position.

    q: (B, H, 1, dh) -> rotated by the absolute position ``pos``.
    """
    half = q.shape[-1] // 2
    freqs = 1.0 / (base ** (torch.arange(half, device=q.device, dtype=torch.float32) / half))
    ang = pos * freqs  # (half,)
    cos, sin = ang.cos(), ang.sin()
    x1, x2 = q[..., :half].float(), q[..., half:].float()
    return torch.cat([x1 * cos - x2 * sin, x1 * sin + x2 * cos], -1).type_as(q)


class _CachedDecoder:
    """The model's own decoder weights, stepped one position at a time."""

    def __init__(self, dec: Any, memory: torch.Tensor, n: torch.Tensor) -> None:
        self.dec = dec
        b, t, d = memory.shape
        self.mask = (torch.arange(t, device=memory.device)[None, :] < n[:, None])[:, None, None, :]
        self.cross: list[tuple[torch.Tensor, torch.Tensor]] = []
        for layer in dec.layers:
            kv = layer.kv(memory).view(b, t, 2, layer.heads, d // layer.heads).permute(2, 0, 3, 1, 4)
            k, v = layer.cross_k_norm(kv[0]), kv[1]
            self.cross.append((k, v))
        self.self_k: list[torch.Tensor | None] = [None] * len(dec.layers)
        self.self_v: list[torch.Tensor | None] = [None] * len(dec.layers)
        self.pos = 0

    def step(self, tok: torch.Tensor) -> torch.Tensor:
        """tok (B,) long -> next-token logits (B, V)."""
        dec = self.dec
        y = dec.drop(dec.embed(tok[:, None]))  # (B, 1, d)
        for li, layer in enumerate(dec.layers):
            b, _, d = y.shape
            h, dh = layer.heads, d // layer.heads
            p = layer.dropout if layer.training else 0.0
            qkv = layer.qkv(layer.norm1(y)).view(b, 1, 3, h, dh).permute(2, 0, 3, 1, 4)
            q1, k1, v1 = layer.self_q_norm(qkv[0]), layer.self_k_norm(qkv[1]), qkv[2]
            q1 = _rope_at(q1, self.pos, layer.base)
            k1 = _rope_at(k1, self.pos, layer.base)
            if self.self_k[li] is None:
                kk, vv = k1, v1
            else:
                kk = torch.cat([self.self_k[li], k1], dim=2)
                vv = torch.cat([self.self_v[li], v1], dim=2)
            self.self_k[li], self.self_v[li] = kk, vv
            a = F.scaled_dot_product_attention(q1, kk, vv, is_causal=False, dropout_p=p)
            y = y + layer.drop(layer.self_out(a.transpose(1, 2).reshape(b, 1, d)))
            q = layer.q(layer.norm2(y)).view(b, 1, h, dh).transpose(1, 2)
            q = layer.cross_q_norm(q)
            ck, cv = self.cross[li]
            a = F.scaled_dot_product_attention(q, ck, cv, attn_mask=self.mask, dropout_p=p)
            y = y + layer.drop(layer.cross_out(a.transpose(1, 2).reshape(b, 1, d)))
            y = y + layer.ff(y)
        self.pos += 1
        return (dec.norm(y) @ dec.embed.weight.t())[:, 0]

    def permute(self, src_order: list[int], device: torch.device) -> None:
        """Reorder the per-row self-attention caches after a beam reorder."""
        perm = torch.tensor(src_order, device=device)
        for li in range(len(self.self_k)):
            if self.self_k[li] is not None:
                self.self_k[li] = self.self_k[li].index_select(0, perm)
                self.self_v[li] = self.self_v[li].index_select(0, perm)


def decoder_beam_cached(model: Any, x: torch.Tensor, n: torch.Tensor, decoding: Any):
    """Drop-in replacement for chibi_asr.infer.decoder_beam with a KV cache.

    x (1, T, d), n (1,) -> [(tokens, log-likelihood with the end mark)], at
    most ``decoding.beam``, best first -- same contract and bookkeeping as the
    stock search.
    """
    beam = decoding.beam
    limit = int((n.float() * decoding.length_ratio).long().clamp(min=decoding.min_length)[0])
    xk, nk = x.repeat_interleave(beam, 0), n.repeat_interleave(beam)
    cd = _CachedDecoder(model.decoder, xk, nk)
    tokens = torch.zeros(beam, 1, dtype=torch.long, device=x.device)
    scores = torch.full((beam,), -math.inf, device=x.device)
    scores[0] = 0.0
    finished = []
    with torch.no_grad():
        for step in range(limit):
            lp = F.log_softmax(cd.step(tokens[:, -1]).float(), -1)
            v = lp.shape[1]
            top, idx = (scores[:, None] + lp).view(1, beam * v).topk(2 * beam, -1)
            rows = tokens.new_zeros(beam, tokens.shape[1] + 1)
            new_scores = torch.full((beam,), -math.inf, device=x.device)
            src_order: list[int] = []
            k = 0
            for sc, j in zip(top[0].tolist(), idx[0].tolist()):
                if sc == -math.inf:
                    break
                src, tok = divmod(j, v)
                prev = tokens[src, 1:].tolist()
                if tok == 0 or step + 1 >= limit:
                    finished.append((prev if tok == 0 else prev + [tok], sc))
                    continue
                if k < beam:
                    rows[k, :-1] = tokens[src]
                    rows[k, -1] = tok
                    new_scores[k] = sc
                    src_order.append(src)
                    k += 1
            best_done = max((s / (len(q) + 1) for q, s in finished), default=-math.inf)
            if k == 0 or (len(finished) >= beam and new_scores[0].item() / (step + 2) < best_done):
                break
            # Permute the caches into the surviving row order. Unfilled rows
            # reuse row 0's cache; their scores are -inf so they never win,
            # mirroring the stock search which also runs unfilled rows.
            while len(src_order) < beam:
                src_order.append(0)
            cd.permute(src_order, x.device)
            tokens, scores = rows, new_scores
    return sorted(finished, key=lambda t: -t[1] / (len(t[0]) + 1))[:beam]


def recognize_cached(rec: Any, samples: np.ndarray):
    """Recognizer.recognize() with the beam search swapped for the cached one.

    Every other stage (padding, log-mel, encoder, CTC heads, prefix beam,
    candidate scoring and selection) is the recognizer's own code, so the
    returned Result is built exactly as the stock path builds it.
    """
    from chibi_asr.infer import Result, ctc_greedy

    silence = np.zeros(round(rec.config.decoding.pad * rec.config.audio.sample_rate), np.float32)
    samples = np.concatenate([silence, np.asarray(samples, np.float32), silence])
    if rec.encoder_frames(len(samples)) == 0:
        return Result("", "", [], [], [], "", 0)
    x = rec.encode(rec.log_mel(samples))
    kana = rec.kana(ctc_greedy(rec.kana_log_probs(x)))
    text_lp = rec.text_log_probs(x)
    n = torch.tensor([x.shape[0]], device=rec.device)
    beams = decoder_beam_cached(rec.model, x[None], n, rec.config.decoding)
    prefix = rec.prefix_beam(text_lp)
    cands = rec.candidates(x, text_lp, beams, prefix)
    return Result(kana=kana, ctc=rec.text(ctc_greedy(text_lp)),
                  beams=[(rec.text(q), s) for q, s in beams],
                  prefix=[(rec.text(p), s) for p, s in prefix],
                  candidates=cands,
                  text=cands[rec.select(cands)].text, frames=x.shape[0])
