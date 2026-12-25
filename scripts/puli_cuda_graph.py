"""Full 52-layer + lm_head CUDA Graph decode runner for Loyal Puli 1.5.

Collapses ~1,000 Python/ctypes/CUDA launches per token into 1 single graph.replay(),
eliminating the ~75 ms/tok CPU dispatch bottleneck completely.
"""
import torch
import torch.nn.functional as F
from transformers.models.muse_glimmer.modeling_muse_glimmer import apply_rotary_pos_emb


class CudaGraphRunner:
    """Runs prefill normally, then replays all 52 layers + lm_head in 1 CUDA Graph per decode token."""

    def __init__(self, model, head, max_seq, kernels=None):
        self.model = model
        self.head = head
        self.c = model.config
        self.max_seq = int(max_seq)
        self.n_layers = len(model.layers)
        self.win = int(self.c.sliding_window)
        self.dev = torch.device("cuda")
        self.dtype = torch.bfloat16
        self.kernels = kernels

        # Static KV caches: every layer stores [1, max_seq, 2, 128] or sliding [1, win, 2, 128]
        # (Use max_seq for global, min(max_seq, win) for sliding; zero dynamic slicing!)
        self.k_cache = []
        self.v_cache = []
        self.is_sliding = []
        for i in range(self.n_layers):
            sl = self.c.layer_types[i] == "sliding_attention"
            self.is_sliding.append(sl)
            cap = min(self.max_seq, self.win) if sl else self.max_seq
            self.k_cache.append(torch.zeros((1, cap, 2, 128), device=self.dev, dtype=self.dtype))
            self.v_cache.append(torch.zeros((1, cap, 2, 128), device=self.dev, dtype=self.dtype))

        # Precompute full RoPE tables [max_seq, 128] once on GPU.
        pos_all = torch.arange(self.max_seq, device=self.dev)[None]
        dummy = torch.empty((1, 1, self.c.hidden_size), device=self.dev, dtype=self.dtype)
        cos_all, sin_all = model.rotary_emb(dummy, pos_all)
        self.cos_all = cos_all.squeeze(0).contiguous()  # [max_seq, 128]
        self.sin_all = sin_all.squeeze(0).contiguous()

        # Preallocated graph I/O buffers
        self.static_x = torch.empty((1, 1, self.c.hidden_size), device=self.dev, dtype=self.dtype)
        self.static_pos = torch.zeros((1,), device=self.dev, dtype=torch.long)
        self.static_slot_sl = torch.zeros((1,), device=self.dev, dtype=torch.long)
        self.static_mask_gl = torch.zeros((1, 1, 1, self.max_seq), device=self.dev, dtype=torch.bool)
        sl_cap = min(self.max_seq, self.win)
        self.static_mask_sl = torch.zeros((1, 1, 1, sl_cap), device=self.dev, dtype=torch.bool)
        self.static_tok = torch.zeros((1,), device=self.dev, dtype=torch.long)
        self.pos_idx_gl = torch.arange(self.max_seq, device=self.dev).view(1, 1, 1, self.max_seq)
        self.pos_idx_sl = torch.arange(sl_cap, device=self.dev).view(1, 1, 1, sl_cap)
        self._sl_cap = sl_cap
        self._graph = None
        self._at = 0

    def _decode_body(self):
        m = self.model
        x = self.static_x
        cos = self.cos_all.index_select(0, self.static_pos).view(1, 1, 128)
        sin = self.sin_all.index_select(0, self.static_pos).view(1, 1, 128)

        kn = self.kernels
        if kn is None:
            mask_gl = self.pos_idx_gl <= self.static_pos.view(1, 1, 1, 1)
            self.static_mask_gl.copy_(mask_gl)
            mask_sl = self.pos_idx_sl <= self.static_pos.view(1, 1, 1, 1)
            self.static_mask_sl.copy_(mask_sl)

        for i, b in enumerate(m.layers):
            a = b.self_attn
            if kn is not None:
                h = kn.rmsnorm(x, b.input_layernorm.weight, b.input_layernorm.eps, mode=2)
            else:
                h = b.input_layernorm(x)
            q = a.q_proj(h).view(1, 1, 32, 128).transpose(1, 2)
            k = a.k_proj(h).view(1, 1, 2, 128).transpose(1, 2)
            v = a.v_proj(h).view(1, 1, 2, 128)
            if kn is not None:
                q = kn.rmsnorm(q.contiguous(), None, a.qk_norm.variance_epsilon, mode=0) * a.qk_scale_factor
                k = kn.rmsnorm(k.contiguous(), None, a.qk_norm.variance_epsilon, mode=0)
            else:
                q = a.qk_norm(q) * a.qk_scale_factor
                k = a.qk_norm(k)
            if self.c.layer_rope_theta[i]:
                q, k = apply_rotary_pos_emb(q, k, cos, sin)
            k = k.transpose(1, 2)

            if kn is not None:
                cap = self._sl_cap if self.is_sliding[i] else self.max_seq
                y = kn.decode_attn_gqa(
                    q.transpose(1, 2).contiguous(),
                    k.contiguous(),
                    v.contiguous(),
                    self.k_cache[i],
                    self.v_cache[i],
                    self.static_pos,
                    cap,
                    self.is_sliding[i],
                    scale=float(a.scaling),
                ).reshape(1, 1, -1)
            elif self.is_sliding[i]:
                self.k_cache[i].index_copy_(1, self.static_slot_sl, k)
                self.v_cache[i].index_copy_(1, self.static_slot_sl, v)
                k_all = self.k_cache[i].transpose(1, 2)
                v_all = self.v_cache[i].transpose(1, 2)
                y = F.scaled_dot_product_attention(q, k_all, v_all, attn_mask=self.static_mask_sl, enable_gqa=True).transpose(1, 2).reshape(1, 1, -1)
            else:
                self.k_cache[i].index_copy_(1, self.static_pos, k)
                self.v_cache[i].index_copy_(1, self.static_pos, v)
                k_all = self.k_cache[i].transpose(1, 2)
                v_all = self.v_cache[i].transpose(1, 2)
                y = F.scaled_dot_product_attention(q, k_all, v_all, attn_mask=self.static_mask_gl, enable_gqa=True).transpose(1, 2).reshape(1, 1, -1)
            if kn is not None:
                yg = kn.sigmoid_mul(y.contiguous(), a.gate_proj(h))
                x = kn.rmsnorm_res(a.o_proj(yg), b.post_attention_layernorm.weight, x, b.post_attention_layernorm.eps, mode=2)
                xm = kn.rmsnorm(x, b.pre_feedforward_layernorm.weight, b.pre_feedforward_layernorm.eps, mode=2)
                mf = kn.silu_mul(b.mlp.gate_proj(xm), b.mlp.up_proj(xm))
                x = kn.rmsnorm_res(b.mlp.down_proj(mf), b.post_feedforward_layernorm.weight, x, b.post_feedforward_layernorm.eps, mode=2)
            else:
                x = x + b.post_attention_layernorm(a.o_proj(y * torch.sigmoid(a.gate_proj(h))))
                x = x + b.post_feedforward_layernorm(b.mlp(b.pre_feedforward_layernorm(x)))

        if kn is not None:
            h_out = kn.rmsnorm(x, m.norm.weight, m.norm.variance_epsilon, mode=1)
        else:
            h_out = m.norm(x)
        logits = self.head(h_out)[0, 0]
        self.static_tok.copy_(logits.argmax().view(1))

    def _ensure_graph(self):
        if self._graph is not None:
            return
        # Warmup outside capture so allocator/triton/cuBLAS are ready.
        s_cap = torch.cuda.Stream()
        s_cap.wait_stream(torch.cuda.current_stream())
        with torch.cuda.stream(s_cap):
            for _ in range(2):
                self._decode_body()
        torch.cuda.current_stream().wait_stream(s_cap)

        g = torch.cuda.CUDAGraph()
        with torch.cuda.graph(g):
            self._decode_body()
        self._graph = g

    @torch.inference_mode()
    def prefill_into_cache(self, ids, prefill_chunk=128):
        """Prefill using standard streaming._step, then copy KV cache into static graph buffers."""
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
                # Copy into ring buffer positions [0..L-1] (or wrapped if L >= win).
                if self._at <= self._sl_cap:
                    self.k_cache[i][:, :L].copy_(pk)
                    self.v_cache[i][:, :L].copy_(pv)
                else:
                    # Ring-align last win tokens so slot == pos % win!
                    start_pos = self._at - L
                    slots = (torch.arange(start_pos, self._at, device=self.dev) % self._sl_cap)
                    self.k_cache[i].index_copy_(1, slots, pk)
                    self.v_cache[i].index_copy_(1, slots, pv)
            else:
                self.k_cache[i][:, :self._at].copy_(pk[:, :self._at])
                self.v_cache[i][:, :self._at].copy_(pv[:, :self._at])
        return int(self.head(h_last)[0, 0].argmax())

    @torch.inference_mode()
    def decode_step(self, tok_id):
        """Execute 1 full 30B decode token via ONE single CUDA Graph replay."""
        self._ensure_graph()
        t_tensor = torch.tensor([[tok_id]], device=self.dev, dtype=torch.long)
        emb = self.model.embed_tokens(t_tensor)
        self.static_x.copy_(emb)
        self.static_pos.fill_(self._at)
        self.static_slot_sl.fill_(self._at % self._sl_cap)
        self._graph.replay()
        self._at += 1
        return int(self.static_tok.item())

    @torch.inference_mode()
    def generate(self, ids, count, prefill_chunk=128, recover=True):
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
