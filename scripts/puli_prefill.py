"""Ultra-fast single-pass INT8 Tensor Core prefill and exact prefix KV cache for Loyal Puli 1.5.

Replaces streaming.Stream._step during prefill (no edits to Puli1.5/):
  - Reads and expands each packed ternary matrix ONCE per prefill (eliminating 18x re-expansion).
  - Uses NVRTC ternary_expand_i8 + fused fwht_scale_quant_i8_row + Blackwell 150 TFLOPS torch._int_mm.
  - Falls back cleanly to BF16 F.linear if _int_mm is unavailable or T < 17.
  - Writes KV straight into CudaGraphRunner's ring-buffer cache (zero extra copy).
  - Caches exact token-ID prefixes + pinned-RAM KV snapshots for < 100-150 ms warm TTFT.
"""
import time
from collections import OrderedDict
import torch
import torch.nn.functional as F
from transformers.models.muse_glimmer.modeling_muse_glimmer import apply_rotary_pos_emb


def _common_prefix_len(a, b):
    n = min(len(a), len(b))
    i = 0
    while i < n and a[i] == b[i]:
        i += 1
    return i


class PrefixKvCache:
    """Tracks live GPU KV tokens plus LRU pinned-RAM snapshots for fast multi-turn/tool-loop TTFT."""

    def __init__(self, max_ram_bytes=1_500_000_000):
        self.max_ram_bytes = int(max_ram_bytes)
        self.ram_bytes = 0
        self.live_tokens = []
        self._snaps = OrderedDict()  # tuple(prefix_ids) -> dict(g_k, g_v, s_k, s_v, end_pos, bytes)

    def clear_live(self):
        self.live_tokens = []

    def match(self, prompt_ids, win_cap):
        """Return (mode, match_len, snap) where mode is 'live', 'snap', or 'miss'.

        Ensures we never reuse tokens whose sliding-window KV slots were already overwritten.
        """
        live_len = len(self.live_tokens)
        if live_len > 0:
            lcp = _common_prefix_len(self.live_tokens, prompt_ids)
            # Live rewind is exact if sliding ring buffer has not wrapped past lcp, or exact append.
            if lcp > 0 and (live_len <= win_cap or lcp == live_len):
                # Must leave at least 1 token to prefill for next-token logits!
                use = min(lcp, len(prompt_ids) - 1)
                if use > 0:
                    return "live", use, None

        best_key = None
        best_len = 0
        for key, snap in self._snaps.items():
            end_pos = snap["end_pos"]
            if len(key) >= len(prompt_ids):
                continue
            lcp = _common_prefix_len(key, prompt_ids)
            if lcp == len(key) and lcp > best_len and (end_pos <= win_cap or lcp == end_pos):
                best_len = lcp
                best_key = key
        if best_key is not None:
            self._snaps.move_to_end(best_key)
            return "snap", best_len, self._snaps[best_key]
        return "miss", 0, None

    def save_snapshot(self, tokens, runner):
        """Snapshot current KV cache prefix to CPU RAM (bounded LRU)."""
        if not tokens or self.max_ram_bytes <= 0:
            return
        end_pos = runner._at
        if end_pos != len(tokens):
            return
        key = tuple(tokens)
        if key in self._snaps:
            self._snaps.move_to_end(key)
            return

        g_k, g_v, s_k, s_v = [], [], [], []
        total_b = 0
        for i in range(runner.n_layers):
            if runner.is_sliding[i]:
                sl_len = min(end_pos, runner._sl_cap)
                if end_pos <= runner._sl_cap:
                    tk = runner.k_cache[i][:, :sl_len].detach().to("cpu", non_blocking=False).clone()
                    tv = runner.v_cache[i][:, :sl_len].detach().to("cpu", non_blocking=False).clone()
                else:
                    # Save ring buffer intact so modulo slot mapping remains exact on restore.
                    tk = runner.k_cache[i].detach().to("cpu", non_blocking=False).clone()
                    tv = runner.v_cache[i].detach().to("cpu", non_blocking=False).clone()
                s_k.append(tk)
                s_v.append(tv)
                total_b += (tk.numel() + tv.numel()) * tk.element_size()
            else:
                tk = runner.k_cache[i][:, :end_pos].detach().to("cpu", non_blocking=False).clone()
                tv = runner.v_cache[i][:, :end_pos].detach().to("cpu", non_blocking=False).clone()
                g_k.append(tk)
                g_v.append(tv)
                total_b += (tk.numel() + tv.numel()) * tk.element_size()

        if total_b > self.max_ram_bytes:
            return
        while self.ram_bytes + total_b > self.max_ram_bytes and self._snaps:
            _, old = self._snaps.popitem(last=False)
            self.ram_bytes -= old["bytes"]

        self._snaps[key] = {"end_pos": end_pos, "g_k": g_k, "g_v": g_v, "s_k": s_k, "s_v": s_v, "bytes": total_b}
        self.ram_bytes += total_b

    def restore_snapshot(self, snap, runner):
        gi = si = 0
        end_pos = snap["end_pos"]
        for i in range(runner.n_layers):
            if runner.is_sliding[i]:
                tk, tv = snap["s_k"][si], snap["s_v"][si]
                si += 1
                runner.k_cache[i][:, :tk.shape[1]].copy_(tk, non_blocking=True)
                runner.v_cache[i][:, :tv.shape[1]].copy_(tv, non_blocking=True)
            else:
                tk, tv = snap["g_k"][gi], snap["g_v"][gi]
                gi += 1
                runner.k_cache[i][:, :end_pos].copy_(tk, non_blocking=True)
                runner.v_cache[i][:, :end_pos].copy_(tv, non_blocking=True)
        torch.cuda.current_stream().synchronize()
        runner._at = end_pos


class FastPrefillEngine:
    """Tiled single-expand INT8 Tensor Core prefill writing directly into CudaGraphRunner KV cache."""

    def __init__(self, model, head, kernels, tile_m=6656):
        self.model = model
        self.head = head
        self.kn = kernels
        self.tile_m = int(tile_m)
        self._has_int_mm = hasattr(torch, "_int_mm")
        self._w_i8 = None
        self._ws = None
        self._xq = None
        self._xs = None
        self._y_bf16 = None
        self._quad_w = None

    def _ensure_ws(self, t, max_k, max_m):
        if self._w_i8 is None or self._w_i8.numel() < self.tile_m * max_k:
            self._w_i8 = torch.empty(self.tile_m * max_k, device="cuda", dtype=torch.int8)
            self._ws = torch.empty(self.tile_m, device="cuda", dtype=torch.float32)
        if self._xq is None or self._xq.numel() < t * max_k:
            self._xq = torch.empty(t * max_k, device="cuda", dtype=torch.int8)
            self._xs = torch.empty(t, device="cuda", dtype=torch.float32)
        need_y = t * max_m
        if self._y_bf16 is None or self._y_bf16.numel() < need_y:
            self._y_bf16 = torch.empty(need_y, device="cuda", dtype=torch.bfloat16)

    def _release_ws(self):
        self._w_i8 = None
        self._ws = None
        self._xq = None
        self._xs = None
        self._y_bf16 = None
        self._quad_w = None

    def _linear_int8_tiled(self, x_2d, mat):
        """Clean non-aliasing tiled INT8 Tensor Core linear for [T, K] -> [T, M]."""
        t, k = x_2d.shape
        m = mat.s.size(0)
        kn = self.kn
        xq = self._xq[:t * k].view(t, k)
        xs = self._xs[:t]
        kn.fwht_scale_quant_i8_row(x_2d.contiguous(), mat.d, xq, xs)
        t_mm = t + (t & 1)
        if t_mm != t:
            xq_mm = F.pad(xq, (0, 0, 0, 1))
            xs_mm = F.pad(xs, (0, 1))
        else:
            xq_mm, xs_mm = xq, xs

        out = torch.empty((t, m), device="cuda", dtype=torch.bfloat16)
        tile_m = min(m, self.tile_m)
        for row_off in range(0, m, tile_m):
            mt = min(tile_m, m - row_off)
            w_tile = self._w_i8[:mt * k].view(mt, k)
            ws_tile = self._ws[:mt]
            kn.ternary_expand_i8(mat.q, mat.s, mat.g, mat.r, w_tile, ws_tile, row_off, mt)
            acc = torch._int_mm(xq_mm, w_tile.t())
            kn.scale_i32_to_bf16(acc, xs_mm, ws_tile, out, m_full=m, col_off=row_off, t_out=t)
        return out

    def _proj(self, x_2d, mat):
        t, k = x_2d.shape
        if self._has_int_mm and self.kn is not None and mat.g is not None and mat.r.dtype == torch.float16 and t >= 17:
            return self._linear_int8_tiled(x_2d, mat)
        if mat.g is None and self.kn is not None and t >= 17:
            m = mat.s.size(0)
            z = self.kn.fwht_scale(x_2d.contiguous(), mat.d)
            if self._quad_w is None or self._quad_w.numel() < m * k:
                self._quad_w = torch.empty(m * k, device="cuda", dtype=torch.bfloat16)
            w = self._quad_w[:m * k].view(m, k)
            self.kn.quad_expand_bf16(mat.q, mat.s, w)
            return F.linear(z, w)
        return mat(x_2d.unsqueeze(0)).squeeze(0)

    def _attn_prefill(self, i, runner, start_pos, q_t, k_t, v_t, scaling):
        """Write new KV into runner ring-buffer and compute causal/sliding SDPA fast."""
        t = q_t.shape[2]
        end_pos = start_pos + t
        sl = runner.is_sliding[i]
        cap = runner._sl_cap if sl else runner.max_seq
        kn_b = k_t.transpose(1, 2).contiguous()  # [1, T, 2, 128]
        vn_b = v_t.transpose(1, 2).contiguous()

        if sl:
            # Fast gather past + new before committing wrapped slots into ring buffer!
            if start_pos == 0 and t <= cap:
                runner.k_cache[i][:, :t].copy_(kn_b)
                runner.v_cache[i][:, :t].copy_(vn_b)
                return F.scaled_dot_product_attention(q_t, k_t, v_t, is_causal=t > 1, enable_gqa=True, scale=scaling)
            min_p = max(0, start_pos - (cap - 1))
            n_past = start_pos - min_p
            if n_past > 0:
                if end_pos <= cap:
                    pk = runner.k_cache[i][:, min_p:start_pos]
                    pv = runner.v_cache[i][:, min_p:start_pos]
                else:
                    slots = torch.arange(min_p, start_pos, device="cuda") % cap
                    pk = runner.k_cache[i].index_select(1, slots)
                    pv = runner.v_cache[i].index_select(1, slots)
                k_all = torch.cat((pk, kn_b), dim=1).transpose(1, 2)
                v_all = torch.cat((pv, vn_b), dim=1).transpose(1, 2)
            else:
                k_all, v_all = k_t, v_t
            # Commit new tokens into ring buffer (last <= cap tokens).
            if t >= cap:
                keep_pos = torch.arange(end_pos - cap, end_pos, device="cuda") % cap
                runner.k_cache[i].index_copy_(1, keep_pos, kn_b[:, -cap:])
                runner.v_cache[i].index_copy_(1, keep_pos, vn_b[:, -cap:])
            elif end_pos <= cap:
                runner.k_cache[i][:, start_pos:end_pos].copy_(kn_b)
                runner.v_cache[i][:, start_pos:end_pos].copy_(vn_b)
            else:
                keep_pos = torch.arange(start_pos, end_pos, device="cuda") % cap
                runner.k_cache[i].index_copy_(1, keep_pos, kn_b)
                runner.v_cache[i].index_copy_(1, keep_pos, vn_b)

            if n_past == 0 and t <= cap:
                return F.scaled_dot_product_attention(q_t, k_all, v_all, is_causal=t > 1, enable_gqa=True, scale=scaling)
            n = k_all.shape[2]
            pos_k = torch.arange(n, device="cuda")[None, :]
            out_parts = []
            q_chunk = 256 if n > 4096 else 512
            for s0 in range(0, t, q_chunk):
                e0 = min(t, s0 + q_chunk)
                pos_q = torch.arange(s0, e0, device="cuda")[:, None] + n_past
                lo = max(0, s0 + n_past - (cap - 1))
                hi = min(n, e0 + n_past)
                dist = pos_q - pos_k[:, lo:hi]
                mask = (dist >= 0) & (dist < cap)
                out_parts.append(F.scaled_dot_product_attention(
                    q_t[:, :, s0:e0], k_all[:, :, lo:hi], v_all[:, :, lo:hi],
                    attn_mask=mask, enable_gqa=True, scale=scaling,
                ))
            return torch.cat(out_parts, dim=2)

        # Global layer: direct write + fast causal SDPA!
        runner.k_cache[i][:, start_pos:end_pos].copy_(kn_b)
        runner.v_cache[i][:, start_pos:end_pos].copy_(vn_b)
        if start_pos == 0:
            return F.scaled_dot_product_attention(q_t, k_t, v_t, is_causal=t > 1, enable_gqa=True, scale=scaling)
        k_all = runner.k_cache[i][:, :end_pos].transpose(1, 2)
        v_all = runner.v_cache[i][:, :end_pos].transpose(1, 2)
        pos_k = torch.arange(end_pos, device="cuda")[None, :]
        out_parts = []
        q_chunk = 256 if end_pos > 4096 else 512
        for s0 in range(0, t, q_chunk):
            e0 = min(t, s0 + q_chunk)
            pos_q = torch.arange(s0, e0, device="cuda")[:, None] + start_pos
            mask = pos_q >= pos_k
            out_parts.append(F.scaled_dot_product_attention(
                q_t[:, :, s0:e0], k_all, v_all, attn_mask=mask, enable_gqa=True, scale=scaling,
            ))
        return torch.cat(out_parts, dim=2)

    @torch.inference_mode()
    def prefill(self, ids_suffix, runner, start_pos=0, chunk_size=2048, tap_layers=None, tap_cb=None):
        """Prefill ids_suffix [1, L] starting at start_pos into runner's static KV cache.

        Returns next_tok (int) from the final prompt token's lm_head argmax.
        """
        m = self.model
        kn = self.kn
        c = m.config
        total_l = ids_suffix.shape[1]
        cur_pos = start_pos
        h_last = None
        tap_set = set(tap_layers) if tap_layers else None

        try:
            max_k = max(c.hidden_size, c.intermediate_size)
            max_m = max(c.hidden_size, c.intermediate_size)
            for part in ids_suffix.split(chunk_size, dim=1):
                t = part.shape[1]
                if t >= 17 and self._has_int_mm and kn is not None:
                    self._ensure_ws(t, max_k, max_m)
                x = m.embed_tokens(part).view(t, c.hidden_size)
                cos = runner.cos_all[cur_pos:cur_pos + t].view(1, t, 128)
                sin = runner.sin_all[cur_pos:cur_pos + t].view(1, t, 128)
                for i, b in enumerate(m.layers):
                    a = b.self_attn
                    if kn is not None:
                        h = kn.rmsnorm(x, b.input_layernorm.weight, b.input_layernorm.eps, mode=2)
                    else:
                        h = b.input_layernorm(x)
                    q = self._proj(h, a.q_proj).view(1, t, 32, 128).transpose(1, 2)
                    k = self._proj(h, a.k_proj).view(1, t, 2, 128).transpose(1, 2)
                    v = self._proj(h, a.v_proj).view(1, t, 2, 128).transpose(1, 2)
                    if kn is not None:
                        q = kn.rmsnorm(q.contiguous(), None, a.qk_norm.variance_epsilon, mode=0) * a.qk_scale_factor
                        k = kn.rmsnorm(k.contiguous(), None, a.qk_norm.variance_epsilon, mode=0)
                    else:
                        q = a.qk_norm(q) * a.qk_scale_factor
                        k = a.qk_norm(k)
                    if c.layer_rope_theta[i]:
                        q, k = apply_rotary_pos_emb(q, k, cos, sin)
                    y = self._attn_prefill(i, runner, cur_pos, q, k, v, float(a.scaling))
                    y = y.transpose(1, 2).reshape(t, -1)
                    if kn is not None:
                        yg = kn.sigmoid_mul(y.contiguous(), self._proj(h, a.gate_proj))
                        x = kn.rmsnorm_res(self._proj(yg, a.o_proj), b.post_attention_layernorm.weight, x, b.post_attention_layernorm.eps, mode=2)
                        xm = kn.rmsnorm(x, b.pre_feedforward_layernorm.weight, b.pre_feedforward_layernorm.eps, mode=2)
                        mf = kn.silu_mul(self._proj(xm, b.mlp.gate_proj), self._proj(xm, b.mlp.up_proj))
                        x = kn.rmsnorm_res(self._proj(mf, b.mlp.down_proj), b.post_feedforward_layernorm.weight, x, b.post_feedforward_layernorm.eps, mode=2)
                    else:
                        x = x + b.post_attention_layernorm(self._proj(y * torch.sigmoid(self._proj(h, a.gate_proj)), a.o_proj))
                        xm = b.pre_feedforward_layernorm(x)
                        x = x + b.post_feedforward_layernorm(self._proj(F.silu(self._proj(xm, b.mlp.gate_proj)) * self._proj(xm, b.mlp.up_proj), b.mlp.down_proj))
                    if tap_set is not None and i in tap_set and tap_cb is not None:
                        tap_cb(i, cur_pos, x)
                cur_pos += t
                h_last = x[-1:]
        finally:
            self._release_ws()

        runner._at = cur_pos
        if kn is not None:
            h_norm = kn.rmsnorm(h_last.view(1, 1, -1), m.norm.weight, m.norm.variance_epsilon, mode=1)
        else:
            h_norm = m.norm(h_last.view(1, 1, -1))
        return int(self.head(h_norm)[0, 0].argmax())
