"""OpenAI-compatible Windows CUDA HTTP/SSE server for Loyal Puli 1.5 packed ternary models."""
import argparse
import hashlib
import hmac
import html
import json
import os
import re
import struct
import sys
import threading
import time
import traceback
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

MODEL_ID = "loyal-puli-1.5-30b"
MODEL = None
HEAD = None
TOKENIZER = None
KERNELS = None
GRAPH_RUNNER = None
LOCK = threading.Lock()
ARGS = None
READY = False
LAST_ERROR = ""
SDPA_PATCHED = False

_INVOKE_RX = re.compile(r'<atem:invoke\s+name="([^"]+)"\s*>(.*?)</atem:invoke>', re.S)
_PARAM_RX = re.compile(r'<atem:parameter\s+name="([^"]+)"\s*>(.*?)</atem:parameter>', re.S)
_CTRL_STOP = ("<|eom|>", "<|eot|>", "<|end|>", "<|start|>")


def _runtime_cache_dir():
    d = Path(__file__).resolve().parent / "cache"
    d.mkdir(parents=True, exist_ok=True)
    return d


def verify_cached(model_dir, check_fn, force=False):
    """Verify SHA256SUMS once and cache (size, mtime_ns) outside the model folder."""
    sums_path = model_dir / "SHA256SUMS"
    sums_bytes = sums_path.read_bytes()
    sums_hash = hashlib.sha256(sums_bytes).hexdigest()
    stamp_path = _runtime_cache_dir() / "verify_cache.json"

    current = {}
    for line in sums_bytes.decode("utf-8").splitlines():
        if not line.strip():
            continue
        _, name = line.split("  ", 1)
        p = model_dir / name
        if not p.is_file():
            raise ValueError(f"Missing model file: {name}")
        st = p.stat()
        current[name] = [st.st_size, st.st_mtime_ns]

    if not force and stamp_path.is_file():
        try:
            cached = json.loads(stamp_path.read_text("utf-8"))
            if (
                cached.get("model_dir") == str(model_dir)
                and cached.get("sums_hash") == sums_hash
                and cached.get("files") == current
            ):
                print("INFO: SHA256SUMS verified (cached stamp).", flush=True)
                return
        except Exception:
            pass

    print("INFO: Verifying SHA256SUMS (first run or files changed)...", flush=True)
    check_fn()
    stamp_path.write_text(
        json.dumps({"model_dir": str(model_dir), "sums_hash": sums_hash, "files": current}),
        "utf-8",
    )


def _read_safetensors_to_cuda(path, torch_mod, pin_buf):
    """Read a safetensors file sequentially into a pinned staging buffer to avoid Windows mmap->CUDA stalls."""
    dtypes = {
        "BF16": torch_mod.bfloat16,
        "F16": torch_mod.float16,
        "F32": torch_mod.float32,
        "U8": torch_mod.uint8,
        "I8": torch_mod.int8,
        "I16": torch_mod.int16,
        "I32": torch_mod.int32,
        "I64": torch_mod.int64,
        "BOOL": torch_mod.bool,
    }
    with open(path, "rb") as f:
        hdr_len = struct.unpack("<Q", f.read(8))[0]
        header = json.loads(f.read(hdr_len).decode("utf-8"))
        data_len = os.fstat(f.fileno()).st_size - 8 - hdr_len
        if pin_buf is not None and data_len <= pin_buf.numel():
            buf = pin_buf[:data_len]
            f.readinto(memoryview(buf.numpy()))
            gpu_blob = torch_mod.empty(data_len, dtype=torch_mod.uint8, device="cuda")
            gpu_blob.copy_(buf, non_blocking=True)
            # Synchronize before reusing pin_buf for the next file.
            torch_mod.cuda.current_stream().synchronize()
        else:
            raw = bytearray(data_len)
            f.readinto(raw)
            cpu_blob = torch_mod.frombuffer(raw, dtype=torch_mod.uint8)
            gpu_blob = cpu_blob.to("cuda")

    # Wait for the single DMA copy before slicing tensors (one copy per file, not hundreds).
    out = {}
    for k, meta in header.items():
        if k == "__metadata__":
            continue
        start, end = meta["data_offsets"]
        dt = dtypes[meta["dtype"]]
        shape = meta["shape"]
        out[k] = gpu_blob[start:end].view(dt).view(shape)
    return out


def fast_load(model_dir):
    """Load packed Puli 1.5 weights onto CUDA via pinned DMA staging (zero edits to model files)."""
    import torch
    from torch import nn
    from safetensors.torch import load_file
    import chat
    from transformers.models.muse_glimmer.modeling_muse_glimmer import (
        MuseGlimmerTextModel,
        MuseGlimmerTextRotaryEmbedding,
    )
    from transformers.models.muse_glimmer.configuration_muse_glimmer import MuseGlimmerTextConfig

    cfg = MuseGlimmerTextConfig(**json.loads((model_dir / "config.json").read_text("utf-8"))["text_config"])
    cfg._attn_implementation = "sdpa"
    with torch.device("meta"):
        m = MuseGlimmerTextModel(cfg)
    dev = "cuda"
    m.rotary_emb = MuseGlimmerTextRotaryEmbedding(cfg).to(dev)

    # Single reusable 256 MiB pinned buffer gives ~13 GB/s PCIe H2D without doubling RAM.
    try:
        pin_buf = torch.empty(256 * 1024 * 1024, dtype=torch.uint8, pin_memory=True)
    except Exception:
        pin_buf = None

    # Keep embedding table (~550 MiB) on CPU on 8 GB GPUs to prevent WDDM VRAM thrashing.
    free_before, total_vram = torch.cuda.mem_get_info()
    emb_on_cpu = total_vram <= 9_500_000_000 or free_before < 7_600_000_000
    if emb_on_cpu:
        emb_d = load_file(model_dir / "embedding.st", device="cpu")
        base_emb = chat.Embedding(emb_d, cfg)

        class _CpuEmbedding(nn.Module):
            def __init__(self, inner, out_dev):
                super().__init__()
                self.inner = inner
                self.out_dev = out_dev

            def forward(self, ids):
                return self.inner(ids.cpu()).to(self.out_dev, non_blocking=True)

        m.embed_tokens = _CpuEmbedding(base_emb, dev)
        print("INFO: Offloaded embedding.st (~550 MiB) to CPU for 8 GB VRAM headroom.", flush=True)
    else:
        m.embed_tokens = chat.Embedding(_read_safetensors_to_cuda(model_dir / "embedding.st", torch, pin_buf), cfg)
    h = _read_safetensors_to_cuda(model_dir / "head.st", torch, pin_buf)
    m.norm.weight = nn.Parameter(h["model.language_model.norm.weight"], requires_grad=False)
    head = chat.Matrix(h, "lm_head.weight")

    scales_cpu = load_file(model_dir / "scales.st", device="cpu")
    scales_gpu = {k: v.to(dev) for k, v in scales_cpu.items()}
    per_layer = [{} for _ in range(len(m.layers))]
    for k, v in scales_gpu.items():
        idx_str, rest = k.split(".", 1)
        per_layer[int(idx_str)][rest] = v

    for i, b in enumerate(m.layers):
        d = _read_safetensors_to_cuda(model_dir / f"layer-{i:02}.st", torch, pin_buf)
        d.update(per_layer[i])
        for k, l in list(b.named_modules()):
            if isinstance(l, nn.Linear):
                b.set_submodule(k, chat.Matrix(d, k + ".weight"))
            elif "layernorm" in k:
                l.weight = nn.Parameter(d[k + ".weight"], requires_grad=False)

    torch.cuda.synchronize()
    del pin_buf
    assert not any(p.is_meta for p in m.parameters())
    return m.eval(), head


def install_sdpa_fallback():
    global SDPA_PATCHED
    import torch
    import torch.nn.functional as F
    import fa

    def _sdpa_flash_fallback(q, k, v, window):
        m, n = q.shape[1], k.shape[1]
        q_t = q.transpose(1, 2)
        k_t = k.transpose(1, 2)
        v_t = v.transpose(1, 2)
        if m == 1:
            if window >= 0 and n > window + 1:
                k_t = k_t[:, :, -(window + 1):, :]
                v_t = v_t[:, :, -(window + 1):, :]
            out = F.scaled_dot_product_attention(q_t, k_t, v_t, is_causal=False, enable_gqa=True)
            return out.transpose(1, 2)
        # Chunk query rows to avoid materializing giant fp32 attention masks on 8 GB GPUs.
        q_chunk = 64 if n > 4096 else 128
        parts = []
        pos_k = torch.arange(n, device=q.device)[None, :]
        for start in range(0, m, q_chunk):
            end = min(start + q_chunk, m)
            pos_q = torch.arange(start, end, device=q.device)[:, None] + (n - m)
            t = pos_q - pos_k
            if window >= 0:
                min_k = max(0, (start + n - m) - window)
                max_k = min(n, (end - 1 + n - m) + 1)
                ks = k_t[:, :, min_k:max_k, :]
                vs = v_t[:, :, min_k:max_k, :]
                ts = pos_q - pos_k[:, min_k:max_k]
                mask = (ts >= 0) & (ts <= window)
            else:
                ks, vs = k_t, v_t
                mask = t >= 0
            parts.append(F.scaled_dot_product_attention(q_t[:, :, start:end, :], ks, vs, attn_mask=mask, enable_gqa=True))
        return torch.cat(parts, dim=2).transpose(1, 2)

    try:
        probe = torch.empty(1, 1, 1, 8, device="cuda", dtype=torch.bfloat16)
        torch.ops.aten._flash_attention_forward(
            probe, probe, probe, None, None, 1, 1, 0.0, True, False, window_size_left=-1, window_size_right=0
        )
        del probe
    except RuntimeError:
        fa.Flash.apply = staticmethod(_sdpa_flash_fallback)
        SDPA_PATCHED = True
        print("INFO: aten._flash_attention_forward unavailable; enabled SDPA fallback.", flush=True)


def _coerce_param(raw, schema_props, name):
    val = html.unescape(raw)
    t = (schema_props.get(name) or {}).get("type") if isinstance(schema_props, dict) else None
    stripped = val.strip()
    if t == "boolean":
        return stripped.lower() == "true"
    if t in ("integer", "number"):
        try:
            return int(stripped) if t == "integer" else float(stripped)
        except Exception:
            return val
    if t in ("array", "object") or (stripped.startswith(("{", "[")) and stripped.endswith(("}", "]"))):
        try:
            return json.loads(stripped)
        except Exception:
            return val
    if stripped == "null":
        return None
    if stripped in ("true", "false"):
        return stripped == "true"
    return val


def parse_atem_calls(body, recipient, tools_map):
    calls = []
    for m in _INVOKE_RX.finditer(body):
        fn_name = html.unescape(m.group(1)).strip() or recipient
        props = ((tools_map.get(fn_name) or {}).get("parameters") or {}).get("properties") or {}
        args = {}
        for pm in _PARAM_RX.finditer(m.group(2)):
            pname = html.unescape(pm.group(1)).strip()
            args[pname] = _coerce_param(pm.group(2), props, pname)
        calls.append({"name": fn_name, "arguments": json.dumps(args, ensure_ascii=False)})
    return calls


def prepare_messages(messages):
    out = []
    for m in messages:
        msg = dict(m)
        if msg.get("role") == "assistant" and msg.get("tool_calls"):
            tcs = []
            for tc in msg["tool_calls"]:
                tc_copy = dict(tc)
                fn = dict(tc_copy.get("function") or {})
                args = fn.get("arguments")
                if isinstance(args, str):
                    try:
                        parsed = json.loads(args) if args.strip() else {}
                        fn["arguments"] = parsed if isinstance(parsed, dict) else {"value": parsed}
                    except Exception:
                        fn["arguments"] = {}
                elif not isinstance(args, dict):
                    fn["arguments"] = {}
                tc_copy["function"] = fn
                tcs.append(tc_copy)
            msg["tool_calls"] = tcs
        out.append(msg)
    return out


class ChannelStreamParser:
    """Incrementally parses Muse Glimmer's to=<recipient><|message|>...<|eom|> protocol."""

    def __init__(self, tools_map):
        self.tools_map = tools_map
        self.state = "header"
        self.buf = ""
        self.recipient = "user"
        self.tool_buf = ""
        self.emitted_reasoning = False
        self.emitted_content = False
        self.tool_calls = []
        self._need_reasoning_sep = False

    def feed(self, text):
        events = []
        self.buf += text
        while self.buf:
            if self.state == "header":
                m_idx = self.buf.find("<|message|>")
                if m_idx == -1:
                    if len(self.buf) > 160:
                        self.recipient = "user"
                        self.state = "body"
                        continue
                    break
                header = self.buf[:m_idx]
                self.buf = self.buf[m_idx + len("<|message|>"):]
                rm = re.search(r"to=([^\s<]+)", header)
                self.recipient = rm.group(1).strip() if rm else "user"
                if self.recipient in ("self", "commentary") and self.emitted_reasoning:
                    self._need_reasoning_sep = True
                self.tool_buf = ""
                self.state = "body"
                continue

            end_idx = -1
            end_tok = ""
            for tok in _CTRL_STOP:
                idx = self.buf.find(tok)
                if idx != -1 and (end_idx == -1 or idx < end_idx):
                    end_idx = idx
                    end_tok = tok

            if end_idx != -1:
                chunk = self.buf[:end_idx]
                self.buf = self.buf[end_idx + len(end_tok):]
                self._emit_body(chunk, events)
                if self.recipient not in ("self", "commentary", "user") or "<atem:function_calls>" in self.tool_buf:
                    self._flush_tool_buf(events)
                self.state = "header"
                continue

            hold = 0
            lt = self.buf.rfind("<")
            if lt != -1 and len(self.buf) - lt <= 12:
                hold = len(self.buf) - lt
            safe = self.buf[:len(self.buf) - hold] if hold else self.buf
            if not safe:
                break
            self.buf = self.buf[len(safe):]
            self._emit_body(safe, events)
        return events

    def finish(self):
        events = []
        if self.state == "body" and self.buf:
            self._emit_body(self.buf, events)
            self.buf = ""
        if self.tool_buf:
            self._flush_tool_buf(events)
        return events

    def _emit_body(self, chunk, events):
        if not chunk:
            return
        if self.recipient in ("self", "commentary"):
            if self._need_reasoning_sep:
                events.append(("reasoning", "\n\n"))
                self._need_reasoning_sep = False
            self.emitted_reasoning = True
            events.append(("reasoning", chunk))
        elif self.recipient == "user":
            if "<atem:" in chunk or self.tool_buf:
                self.tool_buf += chunk
            else:
                self.emitted_content = True
                events.append(("content", chunk))
        else:
            self.tool_buf += chunk

    def _flush_tool_buf(self, events):
        raw = self.tool_buf
        self.tool_buf = ""
        calls = parse_atem_calls(raw, self.recipient, self.tools_map)
        for c in calls:
            idx = len(self.tool_calls)
            tc = {
                "index": idx,
                "id": f"call_{int(time.time() * 1000)}_{idx}",
                "type": "function",
                "function": c,
            }
            self.tool_calls.append(tc)
            events.append(("tool_call", tc))
        if not calls and raw.strip():
            self.emitted_content = True
            events.append(("content", raw))


def load_model():
    global MODEL, HEAD, TOKENIZER, KERNELS, GRAPH_RUNNER, READY
    t0 = time.perf_counter()
    model_dir = Path(ARGS.model_dir).resolve()
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    sys.path.insert(0, str(model_dir))
    import torch

    if not torch.cuda.is_available():
        raise RuntimeError("CUDA is not available in this Python environment. Re-run Puli 1.5 Auto-Setup.")
    if not ARGS.no_sdpa_fallback:
        install_sdpa_fallback()

    from unpack import check
    from transformers import AutoTokenizer

    if not ARGS.skip_verify:
        verify_cached(model_dir, check, force=ARGS.force_verify)

    try:
        from puli_cuda_kernels import PuliCudaKernels
        KERNELS = PuliCudaKernels(Path(__file__).resolve().parent / "cache")
        print("INFO: Loaded NVRTC CUDA C fast kernels (fwht + ternary + quad4 + rmsnorm + gqa_attn).", flush=True)
    except Exception as ex:
        KERNELS = None
        print(f"WARN: Fast CUDA C kernels unavailable ({ex}); using Triton fallback.", flush=True)

    print(f"INFO: Loading {model_dir} onto {torch.cuda.get_device_name(0)}...", flush=True)
    with ThreadPoolExecutor(1) as pool:
        tok_fut = pool.submit(AutoTokenizer.from_pretrained, model_dir, local_files_only=True)
        try:
            MODEL, HEAD = fast_load(model_dir)
        except Exception as ex:
            print(f"WARN: Fast pinned load failed ({ex}); falling back to chat.load().", flush=True)
            import chat
            MODEL, HEAD = chat.load()
        TOKENIZER = tok_fut.result()

    if KERNELS is not None:
        from puli_cuda_kernels import patch_matrix_forward
        patch_matrix_forward(MODEL, HEAD, KERNELS)

    GRAPH_RUNNER = None
    torch.cuda.empty_cache()
    READY = True
    vram = round(torch.cuda.max_memory_allocated() / 1e9, 2)
    print(f"INFO: Model ready in {time.perf_counter() - t0:.2f}s. Peak VRAM: {vram} GB. SDPA fallback: {SDPA_PATCHED}. Fast CUDA: {KERNELS is not None}", flush=True)


def build_prompt_ids(messages, tools, effort):
    msgs = prepare_messages(messages)
    kwargs = dict(tokenize=True, return_dict=False, reasoning_effort=effort, add_generation_prompt=True)
    if tools:
        kwargs["tools"] = tools
    return TOKENIZER.apply_chat_template(msgs, **kwargs)


def stream_generate(model, head, ids, count, prefill, recover=True):
    """Stream tokens using CUDA Graph decode (>20 tok/s on RTX 5060) with O(N) _step fallback."""
    global GRAPH_RUNNER
    import torch
    from streaming import Stream, Cycles

    prompt_len = ids.shape[1]
    need_seq = prompt_len + count
    if KERNELS is not None and not ARGS.no_cuda_graph and need_seq <= min(ARGS.max_context, 8192):
        try:
            from puli_cuda_graph import CudaGraphRunner
            if GRAPH_RUNNER is None or GRAPH_RUNNER.max_seq < need_seq:
                cap = min(ARGS.max_context, max(2048, ((need_seq + 1023) // 1024) * 1024))
                GRAPH_RUNNER = None
                torch.cuda.empty_cache()
                GRAPH_RUNNER = CudaGraphRunner(model, head, max_seq=cap, kernels=KERNELS)
            yield from GRAPH_RUNNER.generate(ids, count, prefill, recover=recover)
            return
        except Exception as ex:
            print(f"WARN: CUDA Graph decode failed ({ex}); falling back to eager O(N) stream.", flush=True)
            GRAPH_RUNNER = None
            torch.cuda.empty_cache()

    s = Stream(model, head, need_seq)
    cycle = Cycles() if recover else None
    h = None
    for part in ids.split(prefill, dim=1):
        h = s._step(part)
    for j in range(count):
        tok = int(head(h)[0, 0].argmax())
        if tok in (200001, 200008):
            return
        yield tok
        if cycle is not None and cycle.feed(tok):
            return
        if j + 1 < count:
            h = s._step(ids.new_tensor([[tok]]))


def format_exception(ex):
    msg = str(ex)
    name = type(ex).__name__
    if "OutOfMemoryError" in name or "CUDA out of memory" in msg:
        return 507, "CUDA out of memory. Close other GPU apps or reduce Puli max context in Settings -> Puli 1.5."
    if "Checksum failed" in msg:
        return 500, msg
    return 500, f"{name}: {msg}"


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        pass

    def _auth_ok(self):
        return (not ARGS.api_key) or hmac.compare_digest(self.headers.get("Authorization", ""), f"Bearer {ARGS.api_key}")

    def _send_json(self, code, obj):
        body = json.dumps(obj).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _send_error_json(self, code, message):
        self._send_json(code, {"error": {"message": message, "type": "server_error"}})

    def do_GET(self):
        if not self._auth_ok():
            return self._send_error_json(401, "Unauthorized")
        path = self.path.split("?", 1)[0]
        if path == "/health":
            return self._send_json(200, {"status": "ok", "sdpa_fallback": SDPA_PATCHED}) if READY else self._send_json(503, {"status": "loading", "error": LAST_ERROR})
        if path == "/v1/models":
            return self._send_json(200, {"object": "list", "data": [{"id": MODEL_ID, "object": "model", "owned_by": "LoyalAI"}]})
        if path == "/props":
            return self._send_json(200, {"default_generation_settings": {"n_ctx": ARGS.max_context}})
        return self._send_error_json(404, f"Unknown endpoint: {path}")

    def do_POST(self):
        if not self._auth_ok():
            return self._send_error_json(401, "Unauthorized")
        path = self.path.split("?", 1)[0]
        if path != "/v1/chat/completions":
            return self._send_error_json(404, f"Unknown endpoint: {path}")
        if not READY:
            return self._send_error_json(503, "Model is still loading.")

        try:
            length = int(self.headers.get("Content-Length", "0"))
            req = json.loads(self.rfile.read(length).decode("utf-8"))
        except Exception as ex:
            return self._send_error_json(400, f"Invalid JSON request: {ex}")

        messages = req.get("messages") or []
        if not messages:
            return self._send_error_json(400, "Request must include non-empty messages.")

        tools = req.get("tools") or None
        tools_map = {}
        if tools:
            for t in tools:
                fn = t.get("function") if isinstance(t, dict) and t.get("function") else t
                if isinstance(fn, dict) and fn.get("name"):
                    tools_map[fn["name"]] = fn

        ct_kwargs = req.get("chat_template_kwargs") or {}
        effort = str(ct_kwargs.get("reasoning_effort") or req.get("reasoning_effort") or ARGS.strength).lower()
        if effort not in ("low", "medium", "high", "xhigh"):
            effort = ARGS.strength

        try:
            max_tokens = max(1, int(req.get("max_tokens") or req.get("max_completion_tokens") or 1024))
        except Exception:
            max_tokens = 1024
        stream = bool(req.get("stream", False))

        with LOCK:
            headers_sent = False
            try:
                import torch
                from streaming import Stream, Cycles

                ids_list = build_prompt_ids(messages, tools, effort)
                prompt_len = len(ids_list)
                free = min(MODEL.config.max_position_embeddings, ARGS.max_context) - prompt_len
                if free <= 0:
                    return self._send_error_json(400, f"Prompt ({prompt_len} tokens) exceeds Puli max context ({ARGS.max_context}). Increase it in Settings -> Puli 1.5.")
                count = min(max_tokens, free)
                free_vram, _ = torch.cuda.mem_get_info()
                eff_prefill = min(ARGS.prefill, 128) if free_vram < 1_500_000_000 else min(ARGS.prefill, 256)
                print(
                    f"REQ: prompt={prompt_len} tools={len(tools_map)} count={count} stream={stream} effort={effort} prefill={eff_prefill} free_vram={free_vram/1e9:.2f}GB",
                    flush=True,
                )
                ids = torch.tensor([ids_list], device="cuda")

                cid = f"chatcmpl-{int(time.time() * 1000)}"
                created = int(time.time())
                parser = ChannelStreamParser(tools_map)
                t0 = time.perf_counter()
                first_tok_t = None
                gen_tokens = []
                stopped_by_loop = False

                if stream:
                    self.send_response(200)
                    self.send_header("Content-Type", "text/event-stream; charset=utf-8")
                    self.send_header("Cache-Control", "no-cache")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    headers_sent = True

                    def emit(obj):
                        self.wfile.write(f"data: {json.dumps(obj, ensure_ascii=False)}\n\n".encode("utf-8"))
                        self.wfile.flush()

                    def send_events(evts):
                        for kind, payload in evts:
                            if kind == "reasoning":
                                delta_obj = {"role": "assistant", "reasoning_content": payload}
                            elif kind == "content":
                                delta_obj = {"role": "assistant", "content": payload}
                            else:
                                delta_obj = {"role": "assistant", "tool_calls": [payload]}
                            emit({
                                "id": cid, "object": "chat.completion.chunk", "created": created, "model": MODEL_ID,
                                "choices": [{"index": 0, "delta": delta_obj, "finish_reason": None}],
                            })

                    prev_text = ""
                    with torch.inference_mode():
                        for tok in stream_generate(MODEL, HEAD, ids, count, eff_prefill, recover=not ARGS.no_recover):
                            if first_tok_t is None:
                                first_tok_t = time.perf_counter() - t0
                                print(f"INFO: first token in {first_tok_t:.2f}s", flush=True)
                            gen_tokens.append(tok)
                            cur_text = TOKENIZER.decode(gen_tokens, skip_special_tokens=False)
                            delta = cur_text[len(prev_text):]
                            prev_text = cur_text
                            if delta:
                                send_events(parser.feed(delta))
                    send_events(parser.finish())
                    elapsed = max(1e-6, time.perf_counter() - t0)
                    finish = "tool_calls" if parser.tool_calls else ("length" if (len(gen_tokens) >= count or stopped_by_loop) else "stop")
                    tps = round(len(gen_tokens) / elapsed, 2)
                    print(f"DONE: {len(gen_tokens)} tok in {elapsed:.2f}s ({tps} tok/s) finish={finish} tools={len(parser.tool_calls)}", flush=True)
                    emit({
                        "id": cid, "object": "chat.completion.chunk", "created": created, "model": MODEL_ID,
                        "choices": [{"index": 0, "delta": {}, "finish_reason": finish}],
                        "usage": {"prompt_tokens": prompt_len, "completion_tokens": len(gen_tokens), "total_tokens": prompt_len + len(gen_tokens)},
                        "timings": {"predicted_per_second": tps},
                    })
                    self.wfile.write(b"data: [DONE]\n\n")
                    self.wfile.flush()
                    return

                with torch.inference_mode():
                    gen_tokens = list(stream_generate(MODEL, HEAD, ids, count, eff_prefill, recover=not ARGS.no_recover))
                elapsed = max(1e-6, time.perf_counter() - t0)
                tps = round(len(gen_tokens) / elapsed, 2)
                raw = TOKENIZER.decode(gen_tokens, skip_special_tokens=False)
                evts = parser.feed(raw) + parser.finish()
                reasoning = "".join(p for k, p in evts if k == "reasoning").strip()
                answer = "".join(p for k, p in evts if k == "content").strip()
                msg = {"role": "assistant", "content": answer}
                if reasoning:
                    msg["reasoning_content"] = reasoning
                if parser.tool_calls:
                    msg["tool_calls"] = [{"id": tc["id"], "type": "function", "function": tc["function"]} for tc in parser.tool_calls]
                finish = "tool_calls" if parser.tool_calls else ("length" if len(gen_tokens) >= count else "stop")
                print(f"DONE: {len(gen_tokens)} tok in {elapsed:.2f}s ({tps} tok/s) finish={finish} (non-stream)", flush=True)
                return self._send_json(200, {
                    "id": cid, "object": "chat.completion", "created": created, "model": MODEL_ID,
                    "choices": [{"index": 0, "message": msg, "finish_reason": finish}],
                    "usage": {"prompt_tokens": prompt_len, "completion_tokens": len(gen_tokens), "total_tokens": prompt_len + len(gen_tokens)},
                    "timings": {"predicted_per_second": tps},
                })
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                print("INFO: Client disconnected; stopped generation.", flush=True)
                return
            except Exception as ex:
                traceback.print_exc()
                code, message = format_exception(ex)
                if not headers_sent:
                    return self._send_error_json(code, message)
                try:
                    self.wfile.write(f"data: {json.dumps({'error': {'message': message}})}\n\n".encode("utf-8"))
                    self.wfile.flush()
                except Exception:
                    pass
            finally:
                try:
                    import torch
                    torch.cuda.empty_cache()
                except Exception:
                    pass


def main():
    global ARGS
    os.environ.setdefault("TRITON_DEFAULT_FP_FUSION", "1")
    os.environ.setdefault("HF_HUB_OFFLINE", "1")
    os.environ.setdefault("TRITON_CACHE_DIR", str(Path(__file__).resolve().parent / "triton-cache"))

    ap = argparse.ArgumentParser()
    ap.add_argument("--model-dir", required=True)
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=8080)
    ap.add_argument("--api-key", default="")
    ap.add_argument("--max-context", type=int, default=8192)
    ap.add_argument("--prefill", type=int, default=1024)
    ap.add_argument("--strength", default="low")
    ap.add_argument("--skip-verify", action="store_true")
    ap.add_argument("--force-verify", action="store_true")
    ap.add_argument("--no-recover", action="store_true")
    ap.add_argument("--no-sdpa-fallback", action="store_true")
    ap.add_argument("--no-cuda-graph", action="store_true")
    ARGS = ap.parse_args()

    load_model()
    srv = ThreadingHTTPServer((ARGS.host, ARGS.port), Handler)
    print(f"INFO: Listening on http://{ARGS.host}:{ARGS.port}", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        srv.server_close()


if __name__ == "__main__":
    main()
