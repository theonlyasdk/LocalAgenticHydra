"""Full 52-layer + lm_head CUDA Graph decode & multi-token speculative verifier for Loyal Puli 1.5.

Supports:
  - Single-token decode_step() with fused fwht+int8, ternary_mv_perm (~270 GB/s),
    fused qk_norm_rope, and Split-K GQA attention (zero __syncthreads in loop!).
  - Multi-token verify_step(tok_ids) for W in {4, 5, 8, 16} using coalesced
    INT8 Tensor Core mma.sync.m16n8k32 (1,400-2,000+ GB/s eq!) in 1 CUDA Graph replay.
  - Optional hidden-state tap buffers at target layers [1, 13, 25, 37, 49] for DFlash-2.
"""
import torch
import torch.nn.functional as F
from transformers.models.muse_glimmer.modeling_muse_glimmer import apply_rotary_pos_emb


class CudaGraphRunner:
    """Runs fast prefill, single-token CUDA Graph decode, and W-token CUDA Graph verification."""

    def __init__(self, model, head, max_seq, kernels=None, prefill_engine=None, tap_layers=None):
        self.model = model
        self.head = head
        self.c = model.config
        self.max_seq = int(max_seq)
        self.n_layers = len(model.layers)
        self.win = int(self.c.sliding_window)
        self.dev = torch.device("cuda")
        self.dtype = torch.bfloat16
        self.kernels = kernels
        self.prefill_engine = prefill_engine
        self.tap_layers = list(tap_layers) if tap_layers else []
        self._tap_set = set(self.tap_layers)
        self._tap_idx = {li: idx for idx, li in enumerate(self.tap_layers)}

        # Static ring-buffer KV caches (sliding: min(max_seq, win), global: max_seq)
        self.k_cache = []
        self.v_cache = []
        self.is_sliding = []
        for i in range(self.n_layers):
            sl = self.c.layer_types[i] == "sliding_attention"
            self.is_sliding.append(sl)
            cap = min(self.max_seq, self.win) if sl else self.max_seq
            self.k_cache.append(torch.zeros((1, cap, 2, 128), device=self.dev, dtype=self.dtype))
            self.v_cache.append(torch.zeros((1, cap, 2, 128), device=self.dev, dtype=self.dtype))

        pos_all = torch.arange(self.max_seq, device=self.dev)[None]
        dummy = torch.empty((1, 1, self.c.hidden_size), device=self.dev, dtype=self.dtype)
        cos_all, sin_all = model.rotary_emb(dummy, pos_all)
        self.cos_all = cos_all.squeeze(0).contiguous()
        self.sin_all = sin_all.squeeze(0).contiguous()

        self._sl_cap = min(self.max_seq, self.win)
        self.static_pos = torch.zeros((1,), device=self.dev, dtype=torch.long)
        self.static_slot_sl = torch.zeros((1,), device=self.dev, dtype=torch.long)
        self._at = 0

        # Per-W static buffers and captured CUDA Graphs (W=1 for decode, W=5/8/16 for speculative verify)
        self._graphs = {}
        self._io = {}
        self._sl_layers = [i for i, sl in enumerate(self.is_sliding) if sl]
        self._sl_bak_k = None
        self._sl_bak_v = None
        self._sl_bak_slots = None
        self._sl_bak_at = -1

    def _get_io(self, w):
        io = self._io.get(w)
        if io is None:
            io = {
                "x": torch.empty((1, w, self.c.hidden_size), device=self.dev, dtype=self.dtype),
                "toks": torch.zeros((w,), device=self.dev, dtype=torch.long),
                "taps": (
                    torch.empty((len(self.tap_layers), w, self.c.hidden_size), device=self.dev, dtype=self.dtype)
                    if self.tap_layers else None
                ),
            }
            if self.kernels is None and w == 1:
                io["mask_gl"] = torch.zeros((1, 1, 1, self.max_seq), device=self.dev, dtype=torch.bool)
                io["mask_sl"] = torch.zeros((1, 1, 1, self._sl_cap), device=self.dev, dtype=torch.bool)
                io["pidx_gl"] = torch.arange(self.max_seq, device=self.dev).view(1, 1, 1, self.max_seq)
                io["pidx_sl"] = torch.arange(self._sl_cap, device=self.dev).view(1, 1, 1, self._sl_cap)
            self._io[w] = io
        return io

    def set_tap_layers(self, tap_layers):
        """Enable/change target hidden-state tap layers and invalidate graphs so taps capture cleanly."""
        new_layers = list(tap_layers) if tap_layers else []
        if new_layers == self.tap_layers:
            return
        self.tap_layers = new_layers
        self._tap_set = set(new_layers)
        self._tap_idx = {li: idx for idx, li in enumerate(new_layers)}
        self._graphs.clear()
        self._io.clear()

    def _forward_body(self, w, io):
        m = self.model
        kn = self.kernels
        x = io["x"]
        taps = io["taps"]
        d_h = self.c.hidden_size

        if kn is None:
            cos = self.cos_all.index_select(0, self.static_pos).view(1, 1, 128)
            sin = self.sin_all.index_select(0, self.static_pos).view(1, 1, 128)
            io["mask_gl"].copy_(io["pidx_gl"] <= self.static_pos.view(1, 1, 1, 1))
            io["mask_sl"].copy_(io["pidx_sl"] <= self.static_pos.view(1, 1, 1, 1))

        for i, b in enumerate(m.layers):
            a = b.self_attn
            if kn is not None:
                h = kn.rmsnorm(x, b.input_layernorm.weight, b.input_layernorm.eps, mode=2)
                if w == 1:
                    q_raw = kn.ternary_mv(h, a.q_proj.q, a.q_proj.s, a.q_proj.g, a.q_proj.r, d=a.q_proj.d).view(1, 1, 32, 128)
                    zk = kn.fwht_scale(h, a.k_proj.d)
                    k_raw = kn.quad_mv(zk, a.k_proj.q, a.k_proj.s).view(1, 1, 2, 128)
                    zv = kn.fwht_scale(h, a.v_proj.d)
                    v = kn.quad_mv(zv, a.v_proj.q, a.v_proj.s).view(1, 1, 2, 128)
                    q, k = kn.qk_norm_rope(
                        q_raw, k_raw, self.cos_all, self.sin_all, self.static_pos,
                        1, a.qk_norm.variance_epsilon, float(a.qk_scale_factor), bool(self.c.layer_rope_theta[i]),
                    )
                    cap = self._sl_cap if self.is_sliding[i] else self.max_seq
                    y = kn.decode_attn_gqa(
                        q, k, v, self.k_cache[i], self.v_cache[i], self.static_pos,
                        cap, self.is_sliding[i], scale=float(a.scaling),
                    ).view(1, 1, -1)
                    g_att = kn.ternary_mv(h, a.gate_proj.q, a.gate_proj.s, a.gate_proj.g, a.gate_proj.r, d=a.gate_proj.d)
                    yg = kn.sigmoid_mul(y, g_att)
                    o_att = kn.ternary_mv(yg, a.o_proj.q, a.o_proj.s, a.o_proj.g, a.o_proj.r, d=a.o_proj.d)
                    x = kn.rmsnorm_res(o_att, b.post_attention_layernorm.weight, x, b.post_attention_layernorm.eps, mode=2)
                    xm = kn.rmsnorm(x, b.pre_feedforward_layernorm.weight, b.pre_feedforward_layernorm.eps, mode=2)
                    mg = kn.ternary_mv(xm, b.mlp.gate_proj.q, b.mlp.gate_proj.s, b.mlp.gate_proj.g, b.mlp.gate_proj.r, d=b.mlp.gate_proj.d)
                    mu = kn.ternary_mv(xm, b.mlp.up_proj.q, b.mlp.up_proj.s, b.mlp.up_proj.g, b.mlp.up_proj.r, d=b.mlp.up_proj.d)
                    mf = kn.silu_mul(mg, mu)
                    md = kn.ternary_mv(mf, b.mlp.down_proj.q, b.mlp.down_proj.s, b.mlp.down_proj.g, b.mlp.down_proj.r, d=b.mlp.down_proj.d)
                    x = kn.rmsnorm_res(md, b.post_feedforward_layernorm.weight, x, b.post_feedforward_layernorm.eps, mode=2)
                else:
                    q_raw = kn.ternary_mm_w(h, a.q_proj.q, a.q_proj.s, a.q_proj.g, a.q_proj.r, w, d=a.q_proj.d).view(1, w, 32, 128)
                    zk = kn.fwht_scale(h, a.k_proj.d)
                    k_raw = kn.quad_mm_w(zk, a.k_proj.q, a.k_proj.s, w).view(1, w, 2, 128)
                    zv = kn.fwht_scale(h, a.v_proj.d)
                    v = kn.quad_mm_w(zv, a.v_proj.q, a.v_proj.s, w).view(1, w, 2, 128)
                    q, k = kn.qk_norm_rope(
                        q_raw, k_raw, self.cos_all, self.sin_all, self.static_pos,
                        w, a.qk_norm.variance_epsilon, float(a.qk_scale_factor), bool(self.c.layer_rope_theta[i]),
                    )
                    cap = self._sl_cap if self.is_sliding[i] else self.max_seq
                    y = kn.verify_attn_gqa(
                        q, k, v, self.k_cache[i], self.v_cache[i], self.static_pos,
                        cap, self.is_sliding[i], w, scale=float(a.scaling),
                    ).view(1, w, -1)
                    g_att = kn.ternary_mm_w(h, a.gate_proj.q, a.gate_proj.s, a.gate_proj.g, a.gate_proj.r, w, d=a.gate_proj.d)
                    yg = kn.sigmoid_mul(y, g_att)
                    o_att = kn.ternary_mm_w(yg, a.o_proj.q, a.o_proj.s, a.o_proj.g, a.o_proj.r, w, d=a.o_proj.d)
                    x = kn.rmsnorm_res(o_att, b.post_attention_layernorm.weight, x, b.post_attention_layernorm.eps, mode=2)
                    xm = kn.rmsnorm(x, b.pre_feedforward_layernorm.weight, b.pre_feedforward_layernorm.eps, mode=2)
                    mg = kn.ternary_mm_w(xm, b.mlp.gate_proj.q, b.mlp.gate_proj.s, b.mlp.gate_proj.g, b.mlp.gate_proj.r, w, d=b.mlp.gate_proj.d)
                    mu = kn.ternary_mm_w(xm, b.mlp.up_proj.q, b.mlp.up_proj.s, b.mlp.up_proj.g, b.mlp.up_proj.r, w, d=b.mlp.up_proj.d)
                    mf = kn.silu_mul(mg, mu)
                    md = kn.ternary_mm_w(mf, b.mlp.down_proj.q, b.mlp.down_proj.s, b.mlp.down_proj.g, b.mlp.down_proj.r, w, d=b.mlp.down_proj.d)
                    x = kn.rmsnorm_res(md, b.post_feedforward_layernorm.weight, x, b.post_feedforward_layernorm.eps, mode=2)
            else:
                h = b.input_layernorm(x)
                q = a.qk_norm(a.q_proj(h).view(1, 1, 32, 128).transpose(1, 2)) * a.qk_scale_factor
                k = a.qk_norm(a.k_proj(h).view(1, 1, 2, 128).transpose(1, 2))
                v = a.v_proj(h).view(1, 1, 2, 128)
                if self.c.layer_rope_theta[i]:
                    q, k = apply_rotary_pos_emb(q, k, cos, sin)
                k = k.transpose(1, 2)
                if self.is_sliding[i]:
                    self.k_cache[i].index_copy_(1, self.static_slot_sl, k)
                    self.v_cache[i].index_copy_(1, self.static_slot_sl, v)
                    y = F.scaled_dot_product_attention(q, self.k_cache[i].transpose(1, 2), self.v_cache[i].transpose(1, 2), attn_mask=io["mask_sl"], enable_gqa=True).transpose(1, 2).reshape(1, 1, -1)
                else:
                    self.k_cache[i].index_copy_(1, self.static_pos, k)
                    self.v_cache[i].index_copy_(1, self.static_pos, v)
                    y = F.scaled_dot_product_attention(q, self.k_cache[i].transpose(1, 2), self.v_cache[i].transpose(1, 2), attn_mask=io["mask_gl"], enable_gqa=True).transpose(1, 2).reshape(1, 1, -1)
                x = x + b.post_attention_layernorm(a.o_proj(y * torch.sigmoid(a.gate_proj(h))))
                x = x + b.post_feedforward_layernorm(b.mlp(b.pre_feedforward_layernorm(x)))

            if taps is not None and i in self._tap_set:
                taps[self._tap_idx[i]].copy_(x.view(w, d_h))

        if kn is not None:
            h_out = kn.rmsnorm(x, m.norm.weight, m.norm.variance_epsilon, mode=1)
            zh = kn.fwht_scale(h_out, self.head.d)
            if w == 1:
                logits = kn.quad_mv(zh, self.head.q, self.head.s).view(1, -1)
            else:
                logits = kn.quad_mm_w(zh, self.head.q, self.head.s, w).view(w, -1)
            kn.argmax_w(logits, io["toks"])
        else:
            h_out = m.norm(x)
            io["toks"].copy_(self.head(h_out)[0, 0].argmax().view(1))

    def _ensure_graph(self, w):
        g = self._graphs.get(w)
        if g is not None:
            return g, self._io[w]
        io = self._get_io(w)
        s_cap = torch.cuda.Stream()
        s_cap.wait_stream(torch.cuda.current_stream())
        with torch.cuda.stream(s_cap):
            for _ in range(2):
                self._forward_body(w, io)
        torch.cuda.current_stream().wait_stream(s_cap)

        g = torch.cuda.CUDAGraph()
        with torch.cuda.graph(g):
            self._forward_body(w, io)
        self._graphs[w] = g
        return g, io

    @torch.inference_mode()
    def prefill_into_cache(self, ids, prefill_chunk=2048, start_pos=0, tap_cb=None):
        if self.prefill_engine is not None:
            return self.prefill_engine.prefill(
                ids, self, start_pos=start_pos, chunk_size=max(512, prefill_chunk),
                tap_layers=self.tap_layers if tap_cb is not None else None, tap_cb=tap_cb,
            )
        from streaming import Stream
        st = Stream(self.model, self.head, self.max_seq)
        h_last = None
        for part in ids.split(prefill_chunk, dim=1):
            h_last = st._step(part)
        self._at = st.at
        for i in range(self.n_layers):
            pk, pv = st.cache[i]
            if self.is_sliding[i]:
                L = pk.shape[1]
                if self._at <= self._sl_cap:
                    self.k_cache[i][:, :L].copy_(pk)
                    self.v_cache[i][:, :L].copy_(pv)
                else:
                    slots = torch.arange(self._at - L, self._at, device=self.dev) % self._sl_cap
                    self.k_cache[i].index_copy_(1, slots, pk)
                    self.v_cache[i].index_copy_(1, slots, pv)
            else:
                self.k_cache[i][:, :self._at].copy_(pk[:, :self._at])
                self.v_cache[i][:, :self._at].copy_(pv[:, :self._at])
        return int(self.head(h_last)[0, 0].argmax())

    @torch.inference_mode()
    def decode_step(self, tok_id, return_taps=False):
        g, io = self._ensure_graph(1)
        t_tensor = torch.tensor([[tok_id]], device=self.dev, dtype=torch.long)
        io["x"].copy_(self.model.embed_tokens(t_tensor))
        self.static_pos.fill_(self._at)
        self.static_slot_sl.fill_(self._at % self._sl_cap)
        g.replay()
        self._at += 1
        tok = int(io["toks"][0].item())
        return (tok, io["taps"]) if return_taps else tok

    @torch.inference_mode()
    def verify_step(self, tok_ids, return_taps=False):
        """Verify W tokens [tok_ids[0..W-1]] in ONE CUDA Graph replay!

        Returns (pred_toks [W], taps [n_tap, W, D] or None).
        KV cache is written at positions [at .. at+W-1], and self._at advances by W.
        Call rollback_to(old_at + n_accepted) on mismatch to restore any wrapped sliding slots!
        """
        w = len(tok_ids)
        if w == 1:
            if return_taps:
                tk, tp = self.decode_step(tok_ids[0], return_taps=True)
                return [tk], tp
            return [self.decode_step(tok_ids[0])], None
        if self._at + w > self._sl_cap:
            n_sl = len(self._sl_layers)
            if self._sl_bak_k is None or self._sl_bak_k.shape[1] < w:
                cap_b = max(w, 16)
                self._sl_bak_k = torch.empty((n_sl, cap_b, 2, 128), device=self.dev, dtype=self.dtype)
                self._sl_bak_v = torch.empty((n_sl, cap_b, 2, 128), device=self.dev, dtype=self.dtype)
            slots = (torch.arange(self._at, self._at + w, device=self.dev) % self._sl_cap)
            for bi, li in enumerate(self._sl_layers):
                self._sl_bak_k[bi, :w].copy_(self.k_cache[li].index_select(1, slots).squeeze(0))
                self._sl_bak_v[bi, :w].copy_(self.v_cache[li].index_select(1, slots).squeeze(0))
            self._sl_bak_slots = slots
            self._sl_bak_at = self._at
        else:
            self._sl_bak_at = -1
        g, io = self._ensure_graph(w)
        t_tensor = torch.tensor([tok_ids], device=self.dev, dtype=torch.long)
        io["x"].copy_(self.model.embed_tokens(t_tensor))
        self.static_pos.fill_(self._at)
        self.static_slot_sl.fill_(self._at % self._sl_cap)
        g.replay()
        self._at += w
        preds = io["toks"].tolist()
        return (preds, io["taps"]) if return_taps else (preds, None)

    @torch.inference_mode()
    def rollback_to(self, new_at):
        """Roll back KV write pointer to new_at after speculative mismatch, restoring wrapped sliding slots."""
        if self._sl_bak_at >= 0 and new_at < self._at:
            keep = max(0, new_at - self._sl_bak_at)
            w = self._sl_bak_slots.numel()
            if keep < w:
                rest_slots = self._sl_bak_slots[keep:]
                for bi, li in enumerate(self._sl_layers):
                    self.k_cache[li].index_copy_(1, rest_slots, self._sl_bak_k[bi, keep:w].unsqueeze(0))
                    self.v_cache[li].index_copy_(1, rest_slots, self._sl_bak_v[bi, keep:w].unsqueeze(0))
        self._at = new_at
        self._sl_bak_at = -1

    @torch.inference_mode()
    def generate(self, ids, count, prefill_chunk=2048, recover=True):
        from streaming import Cycles
        cycle = Cycles() if recover else None
        tok = self.prefill_into_cache(ids, prefill_chunk)
        for j in range(count):
            if tok in (200001, 200008):
                return
            yield tok
            if cycle is not None and cycle.feed(tok):
                return
            if j + 1 < count and self._at < self.max_seq:
                tok = self.decode_step(tok)
