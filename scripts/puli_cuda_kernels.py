"""NVRTC-compiled CUDA C kernels for Loyal Puli 1.5 decode (zero external SDKs).

Uses PyTorch's bundled nvrtc64_*.dll and Windows nvcuda.dll. Replaces:
  - codec.rot(x * d)               -> fwht_scale_512_cu (34x faster)
  - packed_ops.linear (ternary)    -> ternary_mv_lut_2row (8-10x faster, aligned uint32 loads)
  - packed_ops.linear (4-bit quad) -> quad_mv_fast (~320 GB/s)
  - MuseGlimmerRMSNorm             -> rmsnorm_bf16 (7 kernels -> 1 kernel)
  - y * sigmoid(g)                 -> sigmoid_mul_bf16 (fused)
  - silu(g) * u                    -> silu_mul_bf16 (fused)
"""
import ctypes
import hashlib
from pathlib import Path
import torch

_CUDA_SRC = r'''
typedef unsigned char uint8_t;
typedef signed char int8_t;
typedef unsigned short uint16_t;
typedef unsigned int uint32_t;

__device__ __forceinline__ float bf16_to_f32(uint16_t h) {
    return __uint_as_float(((uint32_t)h) << 16);
}
__device__ __forceinline__ uint16_t f32_to_bf16(float f) {
    uint32_t u = __float_as_uint(f);
    return (uint16_t)((u + 0x7fffu + ((u >> 16) & 1u)) >> 16);
}
__device__ __forceinline__ float fp16_to_f32(uint16_t h) {
    uint32_t s = ((uint32_t)(h & 0x8000u)) << 16;
    uint32_t e = (h >> 10) & 0x1fu;
    uint32_t m = h & 0x3ffu;
    if (e == 0) {
        if (m == 0) return __uint_as_float(s);
        while (!(m & 0x400u)) { m <<= 1; e--; }
        e++; m &= ~0x400u;
    } else if (e == 31) {
        return __uint_as_float(s | 0x7f800000u | (m << 13));
    }
    return __uint_as_float(s | ((e + 112u) << 23) | (m << 13));
}
__device__ __forceinline__ float gain_val(uint32_t g) {
    return g == 0u ? 0.62f : (g == 1u ? 0.86f : (g == 2u ? 1.12f : 1.48f));
}
__device__ __forceinline__ uint32_t div5_u32(uint32_t x) {
    return __umulhi(x, 0xCCCCCCCDu) >> 2;
}
__device__ __forceinline__ uint32_t load_u32_unaligned(const uint8_t* ptr) {
    const unsigned long long addr = (unsigned long long)ptr;
    const uint32_t shift = (uint32_t)(addr & 3ull) << 3;
    const uint32_t* base = (const uint32_t*)(addr & ~3ull);
    const uint32_t lo = __ldg(base);
    if (shift == 0u) return lo;
    const uint32_t hi = __ldg(base + 1);
    return __funnelshift_r(lo, hi, shift);
}

// Warp-shuffle fused (x * d) -> 512-point orthonormal Walsh-Hadamard transform (bf16 out).
extern "C" __global__ void fwht_scale_512_cu(
    const uint16_t* __restrict__ X,
    const uint16_t* __restrict__ D,
    uint16_t* __restrict__ Y,
    const int n_blocks,
    const int d_is_fp16
) {
    const int lane = threadIdx.x & 31;
    const int blk = blockIdx.x * (blockDim.x >> 5) + (threadIdx.x >> 5);
    if (blk >= n_blocks) return;
    const int base = blk * 512 + lane * 16;

    float v[16];
    #pragma unroll
    for (int i = 0; i < 16; ++i) {
        const float dv = d_is_fp16 ? fp16_to_f32(__ldg(D + base + i)) : bf16_to_f32(__ldg(D + base + i));
        v[i] = bf16_to_f32(__ldg(X + base + i)) * dv;
    }
    #pragma unroll
    for (int step = 1; step < 16; step <<= 1) {
        #pragma unroll
        for (int i = 0; i < 16; i += step * 2) {
            #pragma unroll
            for (int j = 0; j < step; ++j) {
                float a = v[i + j];
                float b = v[i + j + step];
                v[i + j] = a + b;
                v[i + j + step] = a - b;
            }
        }
    }
    #pragma unroll
    for (int mask = 1; mask < 32; mask <<= 1) {
        const bool hi = (lane & mask) != 0;
        #pragma unroll
        for (int i = 0; i < 16; ++i) {
            float other = __shfl_xor_sync(0xffffffffu, v[i], mask);
            v[i] = hi ? (other - v[i]) : (v[i] + other);
        }
    }
    const float inv = 0.044194173824159216f;
    #pragma unroll
    for (int i = 0; i < 16; ++i) {
        Y[base + i] = f32_to_bf16(v[i] * inv);
    }
}

// Fast exact 5-trit ternary matvec using:
//   - Precomputed GPU LUTs loaded once into __shared__ (zero exp2f / % 3 / / 3)
//   - Aligned uint32 __funnelshift_r Q reads (2 loads instead of 4 byte loads)
//   - __funnelshift_r 16-trit extraction (zero div3, zero lead branches)
//   - uint4 vectorized X loads reused across 2 rows per warp
//   - Folded -1 trit offset (saves 16 subtracts per group)
extern "C" __global__ void ternary_mv_lut_2row(
    const uint16_t* __restrict__ X,
    const uint8_t* __restrict__ Q,
    const uint8_t* __restrict__ Scale,
    const uint8_t* __restrict__ Gain,
    const uint16_t* __restrict__ Ref,
    const uint32_t* __restrict__ g_tlut,
    const float* __restrict__ g_elut,
    uint16_t* __restrict__ Y,
    const int M,
    const int K
) {
    __shared__ uint32_t t_lut[256];
    __shared__ float e_lut[256];
    const uint32_t tid = threadIdx.x;
    if (tid < 256u) {
        t_lut[tid] = __ldg(g_tlut + tid);
        e_lut[tid] = __ldg(g_elut + tid);
    }
    __syncthreads();

    const uint32_t warp_id = tid >> 5;
    const uint32_t lane = tid & 31;
    const uint32_t row_base = (blockIdx.x * (blockDim.x >> 5) + warp_id) * 2u;
    if ((int)row_base >= M) return;

    const uint32_t n_g16 = (uint32_t)K >> 4;
    const uint32_t ng_s = (uint32_t)K >> 7;
    const uint32_t ng_g = (uint32_t)K >> 6;
    const uint4* X4 = (const uint4*)X;

    float acc0 = 0.0f, acc1 = 0.0f;
    for (uint32_t g = lane; g < n_g16; g += 32u) {
        const uint32_t col = g << 4;
        const uint4 v0 = __ldg(X4 + (g << 1));
        const uint4 v1 = __ldg(X4 + (g << 1) + 1u);
        float xv[16];
        xv[0] = bf16_to_f32(v0.x & 0xffffu); xv[1] = bf16_to_f32(v0.x >> 16);
        xv[2] = bf16_to_f32(v0.y & 0xffffu); xv[3] = bf16_to_f32(v0.y >> 16);
        xv[4] = bf16_to_f32(v0.z & 0xffffu); xv[5] = bf16_to_f32(v0.z >> 16);
        xv[6] = bf16_to_f32(v0.w & 0xffffu); xv[7] = bf16_to_f32(v0.w >> 16);
        xv[8] = bf16_to_f32(v1.x & 0xffffu); xv[9] = bf16_to_f32(v1.x >> 16);
        xv[10] = bf16_to_f32(v1.y & 0xffffu); xv[11] = bf16_to_f32(v1.y >> 16);
        xv[12] = bf16_to_f32(v1.z & 0xffffu); xv[13] = bf16_to_f32(v1.z >> 16);
        xv[14] = bf16_to_f32(v1.w & 0xffffu); xv[15] = bf16_to_f32(v1.w >> 16);
        float xsum = 0.0f;
        #pragma unroll
        for (int p = 0; p < 16; ++p) xsum += xv[p];

        #pragma unroll
        for (uint32_t r = 0; r < 2u; ++r) {
            const uint32_t row = row_base + r;
            if ((int)row < M) {
                const uint32_t idx = row * (uint32_t)K + col;
                const uint32_t bi = div5_u32(idx);
                const uint32_t lead = idx - bi * 5u;
                const uint32_t q4 = load_u32_unaligned(Q + bi);
                const uint32_t w0 = t_lut[q4 & 0xffu];
                const uint32_t w1 = t_lut[(q4 >> 8) & 0xffu];
                const uint32_t w2 = t_lut[(q4 >> 16) & 0xffu];
                const uint32_t w3 = t_lut[q4 >> 24];
                const uint32_t lo = w0 | (w1 << 10) | (w2 << 20) | (w3 << 30);
                const uint32_t hi = w3 >> 2;
                const uint32_t p16 = __funnelshift_r(lo, hi, lead << 1);
                const float sc = e_lut[__ldg(Scale + row * ng_s + (g >> 3))];
                const float a = gain_val((__ldg(Gain + row * ng_g + (g >> 2)) >> ((g & 3u) << 1)) & 3u);
                float loc = -xsum;
                #pragma unroll
                for (int p = 0; p < 16; ++p) {
                    loc += xv[p] * (float)((p16 >> (p * 2)) & 3u);
                }
                if (r == 0u) acc0 += loc * (a * sc);
                else acc1 += loc * (a * sc);
            }
        }
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) {
        acc0 += __shfl_down_sync(0xffffffffu, acc0, off);
        acc1 += __shfl_down_sync(0xffffffffu, acc1, off);
    }
    if (lane == 0) {
        Y[row_base] = f32_to_bf16(acc0 * fp16_to_f32(__ldg(Ref + row_base)));
        if ((int)(row_base + 1u) < M) {
            Y[row_base + 1u] = f32_to_bf16(acc1 * fp16_to_f32(__ldg(Ref + row_base + 1u)));
        }
    }
}

// Fast 4-bit quad matvec (lm_head, k_proj, v_proj) with safe alignment check.
extern "C" __global__ void quad_mv_fast(
    const uint16_t* __restrict__ X,
    const uint8_t* __restrict__ Q,
    const uint16_t* __restrict__ Scale,
    uint16_t* __restrict__ Y,
    const int M,
    const int K
) {
    const uint32_t warp_id = threadIdx.x >> 5;
    const uint32_t lane = threadIdx.x & 31;
    const uint32_t row = blockIdx.x * (blockDim.x >> 5) + warp_id;
    if ((int)row >= M) return;
    const uint32_t kb = (uint32_t)K >> 1;
    const uint32_t s_row = row * ((uint32_t)K >> 6);
    const uint8_t* qp = Q + (size_t)row * kb;
    const uint32_t n32 = kb >> 2;
    const bool aligned = (((unsigned long long)qp) & 3ull) == 0ull;
    float acc = 0.0f;
    for (uint32_t j = lane; j < n32; j += 32u) {
        const uint32_t w = aligned
            ? __ldg(((const uint32_t*)qp) + j)
            : load_u32_unaligned(qp + (j << 2));
        const uint32_t c = j << 3;
        const float sc = fp16_to_f32(__ldg(Scale + s_row + (c >> 6)));
        float local = 0.0f;
        #pragma unroll
        for (int p = 0; p < 8; ++p) {
            local += ((float)((w >> (p * 4)) & 15u) - 7.5f) * bf16_to_f32(__ldg(X + c + p));
        }
        acc += local * sc;
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) {
        acc += __shfl_down_sync(0xffffffffu, acc, off);
    }
    if (lane == 0) {
        Y[row] = f32_to_bf16(acc);
    }
}

// Single-pass fused RMSNorm (bf16 -> bf16, optional bf16 scale weight).
// Replaces 7 eager PyTorch ops per norm (~2,184 launches -> 312 launches!).
extern "C" __global__ void rmsnorm_bf16(
    const uint16_t* __restrict__ X,
    const uint16_t* __restrict__ W,
    uint16_t* __restrict__ Y,
    const int n_rows,
    const int D,
    const float eps,
    const int has_w
) {
    const int row = blockIdx.x;
    if (row >= n_rows) return;
    const int tid = threadIdx.x;
    const int nthreads = blockDim.x;
    const uint16_t* xr = X + row * D;
    uint16_t* yr = Y + row * D;

    float sum_sq = 0.0f;
    for (int i = tid; i < D; i += nthreads) {
        float v = bf16_to_f32(__ldg(xr + i));
        sum_sq += v * v;
    }
    // Warp reduce
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) {
        sum_sq += __shfl_down_sync(0xffffffffu, sum_sq, off);
    }
    __shared__ float shared[8];
    const int warp = tid >> 5;
    const int lane = tid & 31;
    if (lane == 0) shared[warp] = sum_sq;
    __syncthreads();
    if (warp == 0) {
        float val = (lane < (nthreads >> 5)) ? shared[lane] : 0.0f;
        #pragma unroll
        for (int off = 4; off > 0; off >>= 1) {
            val += __shfl_down_sync(0xffffffffu, val, off);
        }
        if (lane == 0) shared[0] = rsqrtf(val / (float)D + eps);
    }
    __syncthreads();
    const float inv = shared[0];
    for (int i = tid; i < D; i += nthreads) {
        float v = bf16_to_f32(__ldg(xr + i)) * inv;
        if (has_w == 1) v *= bf16_to_f32(__ldg(W + i));
        else if (has_w == 2) v *= (1.0f + bf16_to_f32(__ldg(W + i)));
        yr[i] = f32_to_bf16(v);
    }
}

// Fused y * sigmoid(g) (bf16 -> bf16)
extern "C" __global__ void sigmoid_mul_bf16(
    const uint16_t* __restrict__ A,
    const uint16_t* __restrict__ G,
    uint16_t* __restrict__ Y,
    const int N
) {
    const int i = blockIdx.x * blockDim.x + threadIdx.x;
    if (i >= N) return;
    const float g = bf16_to_f32(__ldg(G + i));
    const float s = 1.0f / (1.0f + expf(-g));
    Y[i] = f32_to_bf16(bf16_to_f32(__ldg(A + i)) * s);
}

// Fused silu(g) * u (bf16 -> bf16)
extern "C" __global__ void silu_mul_bf16(
    const uint16_t* __restrict__ G,
    const uint16_t* __restrict__ U,
    uint16_t* __restrict__ Y,
    const int N
) {
    const int i = blockIdx.x * blockDim.x + threadIdx.x;
    if (i >= N) return;
    const float g = bf16_to_f32(__ldg(G + i));
    const float s = g / (1.0f + expf(-g));
    Y[i] = f32_to_bf16(s * bf16_to_f32(__ldg(U + i)));
}

// Fast single-token GQA decode attention + in-place KV cache write!
// - Replaces index_copy_ + bool attn_mask + PyTorch Math SDPA (13.64 ms -> < 0.8 ms across 52 layers!).
// - Reads static_pos directly from GPU memory so CUDA Graph replays work for ANY sequence length!
// - Grid: (32 query heads, 1, 1); 1 block (64 threads) per query head, online softmax over [0..valid_len-1].
extern "C" __global__ void decode_attn_gqa_bf16(
    const uint16_t* __restrict__ Q,       // [32, 128]
    const uint16_t* __restrict__ K_new,   // [2, 128]
    const uint16_t* __restrict__ V_new,   // [2, 128]
    uint16_t* __restrict__ K_cache,       // [cap, 2, 128]
    uint16_t* __restrict__ V_cache,       // [cap, 2, 128]
    const long long* __restrict__ pos_ptr,
    const int cap,
    const int is_sliding,
    const float scale,
    uint16_t* __restrict__ O              // [32, 128]
) {
    const int qh = blockIdx.x;            // 0..31
    const int kvh = qh >> 4;              // 0..1 (GQA 16:1)
    const int tid = threadIdx.x;          // 0..63 (2 dims per thread!)
    const int d0 = tid * 2;
    const long long pos = *pos_ptr;
    const int slot = is_sliding ? (int)(pos % cap) : (int)pos;
    const int valid_len = is_sliding ? ((pos + 1 < cap) ? (int)(pos + 1) : cap) : (int)(pos + 1);

    // One query head per KV group writes the new K/V slot once (before syncthreads/attention).
    if ((qh & 15) == 0 && d0 < 128) {
        const size_t dst = ((size_t)slot * 2 + kvh) * 128 + d0;
        const size_t src = (size_t)kvh * 128 + d0;
        K_cache[dst] = K_new[src];
        K_cache[dst + 1] = K_new[src + 1];
        V_cache[dst] = V_new[src];
        V_cache[dst + 1] = V_new[src + 1];
    }
    __syncthreads();

    // Wait: if we just wrote V/K_new from (qh&15)==0, other blocks with same kvh might read slot!
    // Read K_new/V_new directly when t == slot so there is ZERO cross-block race!
    const float q0 = bf16_to_f32(__ldg(Q + qh * 128 + d0)) * scale;
    const float q1 = bf16_to_f32(__ldg(Q + qh * 128 + d0 + 1)) * scale;

    float m_max = -1e30f;
    float l_sum = 0.0f;
    float o0 = 0.0f;
    float o1 = 0.0f;
    __shared__ float s_red[64];

    for (int t = 0; t < valid_len; ++t) {
        const bool is_cur = (t == slot);
        const uint16_t* kp = is_cur ? (K_new + kvh * 128) : (K_cache + ((size_t)t * 2 + kvh) * 128);
        const uint16_t* vp = is_cur ? (V_new + kvh * 128) : (V_cache + ((size_t)t * 2 + kvh) * 128);
        float dot = q0 * bf16_to_f32(__ldg(kp + d0)) + q1 * bf16_to_f32(__ldg(kp + d0 + 1));
        // Reduce across 64 threads (2 warps) via warp shuffle + tiny smem
        #pragma unroll
        for (int off = 16; off > 0; off >>= 1) dot += __shfl_down_sync(0xffffffffu, dot, off);
        const int warp = tid >> 5;
        const int lane = tid & 31;
        if (lane == 0) s_red[warp] = dot;
        __syncthreads();
        const float score = s_red[0] + s_red[1];
        const float new_max = (score > m_max) ? score : m_max;
        const float exp_old = expf(m_max - new_max);
        const float exp_new = expf(score - new_max);
        m_max = new_max;
        l_sum = l_sum * exp_old + exp_new;
        o0 = o0 * exp_old + exp_new * bf16_to_f32(__ldg(vp + d0));
        o1 = o1 * exp_old + exp_new * bf16_to_f32(__ldg(vp + d0 + 1));
        __syncthreads();
    }
    const float inv_l = (l_sum > 0.0f) ? (1.0f / l_sum) : 0.0f;
    O[qh * 128 + d0] = f32_to_bf16(o0 * inv_l);
    O[qh * 128 + d0 + 1] = f32_to_bf16(o1 * inv_l);
}

// Fused residual_add(x, y) -> x
extern "C" __global__ void rmsnorm_res_bf16(
    const uint16_t* __restrict__ X,
    const uint16_t* __restrict__ W,
    const uint16_t* __restrict__ R,
    uint16_t* __restrict__ Y,
    const int n_rows,
    const int D,
    const float eps,
    const int has_w
) {
    const int row = blockIdx.x;
    if (row >= n_rows) return;
    const int tid = threadIdx.x;
    const int nthreads = blockDim.x;
    const uint16_t* xr = X + row * D;
    const uint16_t* rr = R + row * D;
    uint16_t* yr = Y + row * D;

    float sum_sq = 0.0f;
    for (int i = tid; i < D; i += nthreads) {
        float v = bf16_to_f32(__ldg(xr + i));
        sum_sq += v * v;
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) sum_sq += __shfl_down_sync(0xffffffffu, sum_sq, off);
    __shared__ float shared[8];
    const int warp = tid >> 5;
    const int lane = tid & 31;
    if (lane == 0) shared[warp] = sum_sq;
    __syncthreads();
    if (warp == 0) {
        float val = (lane < (nthreads >> 5)) ? shared[lane] : 0.0f;
        #pragma unroll
        for (int off = 4; off > 0; off >>= 1) val += __shfl_down_sync(0xffffffffu, val, off);
        if (lane == 0) shared[0] = rsqrtf(val / (float)D + eps);
    }
    __syncthreads();
    const float inv = shared[0];
    for (int i = tid; i < D; i += nthreads) {
        float v = bf16_to_f32(__ldg(xr + i)) * inv;
        if (has_w == 1) v *= bf16_to_f32(__ldg(W + i));
        else if (has_w == 2) v *= (1.0f + bf16_to_f32(__ldg(W + i)));
        yr[i] = f32_to_bf16(v + bf16_to_f32(__ldg(rr + i)));
    }
}
'''


class PuliCudaKernels:
    """Loads/caches NVRTC-compiled CUDA C kernels using PyTorch's bundled NVRTC."""

    def __init__(self, cache_dir=None):
        torch.cuda.init()
        _ = torch.empty(1, device="cuda")
        torch_lib = Path(torch.__file__).parent / "lib"
        nvrtc_dll = next((p for p in sorted(torch_lib.glob("nvrtc64_*.dll")) if ".alt." not in p.name), None)
        if nvrtc_dll is None:
            raise RuntimeError("No bundled nvrtc64_*.dll found in PyTorch lib directory.")
        for b in sorted(torch_lib.glob("nvrtc-builtins64_*.dll")):
            ctypes.WinDLL(str(b))
        self._nvrtc = ctypes.CDLL(str(nvrtc_dll))
        self._nvcuda = ctypes.WinDLL("nvcuda.dll")

        major, minor = torch.cuda.get_device_capability()
        arch = f"compute_{major}{minor}"
        cache_root = Path(cache_dir) if cache_dir else Path(__file__).resolve().parent / "cache"
        cache_root.mkdir(parents=True, exist_ok=True)
        src_hash = hashlib.sha256(_CUDA_SRC.encode("utf-8")).hexdigest()[:12]
        ptx_path = cache_root / f"puli_kernels_{arch}_{src_hash}.ptx"

        if ptx_path.is_file():
            ptx_bytes = ptx_path.read_bytes()
        else:
            ptx_bytes = self._compile(_CUDA_SRC, arch)
            ptx_path.write_bytes(ptx_bytes)

        self._mod = ctypes.c_void_p()
        r = self._nvcuda.cuModuleLoadData(ctypes.byref(self._mod), ptx_bytes)
        if r != 0:
            raise RuntimeError(f"cuModuleLoadData failed ({r})")

        self._fn_fwht = self._get_fn("fwht_scale_512_cu")
        self._fn_tern = self._get_fn("ternary_mv_lut_2row")
        self._fn_quad = self._get_fn("quad_mv_fast")
        self._fn_rms = self._get_fn("rmsnorm_bf16")
        self._fn_rms_res = self._get_fn("rmsnorm_res_bf16")
        self._fn_sigmul = self._get_fn("sigmoid_mul_bf16")
        self._fn_silumul = self._get_fn("silu_mul_bf16")
        self._fn_attn = self._get_fn("decode_attn_gqa_bf16")

        trit_list = []
        for i in range(256):
            v = i
            p = 0
            for k in range(5):
                p |= (v % 3) << (k * 2)
                v //= 3
            trit_list.append(p)
        self._tlut = torch.tensor(trit_list, device="cuda", dtype=torch.int32).contiguous()
        c = torch.arange(256, device="cuda", dtype=torch.float32)
        self._elut = torch.exp2((c - 128.0) / 24.0).contiguous()
        self._rot_buf = {}

    def _compile(self, src, arch):
        prog = ctypes.c_void_p()
        assert self._nvrtc.nvrtcCreateProgram(ctypes.byref(prog), src.encode("utf-8"), b"puli_fast.cu", 0, None, None) == 0
        opts = (ctypes.c_char_p * 2)(f"--gpu-architecture={arch}".encode(), b"--use_fast_math")
        res = self._nvrtc.nvrtcCompileProgram(prog, 2, opts)
        if res != 0:
            sz = ctypes.c_size_t()
            self._nvrtc.nvrtcGetProgramLogSize(prog, ctypes.byref(sz))
            buf = ctypes.create_string_buffer(sz.value)
            self._nvrtc.nvrtcGetProgramLog(prog, buf)
            self._nvrtc.nvrtcDestroyProgram(ctypes.byref(prog))
            raise RuntimeError(f"NVRTC compile failed ({res}):\n{buf.value.decode()}")
        psz = ctypes.c_size_t()
        self._nvrtc.nvrtcGetPTXSize(prog, ctypes.byref(psz))
        ptx = ctypes.create_string_buffer(psz.value)
        self._nvrtc.nvrtcGetPTX(prog, ptx)
        self._nvrtc.nvrtcDestroyProgram(ctypes.byref(prog))
        return ptx.raw

    def _get_fn(self, name):
        fn = ctypes.c_void_p()
        r = self._nvcuda.cuModuleGetFunction(ctypes.byref(fn), self._mod, name.encode())
        if r != 0:
            raise RuntimeError(f"cuModuleGetFunction({name}) failed ({r})")
        return fn

    def fwht_scale(self, x, d, out=None):
        if out is None:
            key = x.shape
            out = self._rot_buf.get(key)
            if out is None or out.dtype != x.dtype or out.device != x.device:
                out = torch.empty_like(x)
                self._rot_buf[key] = out
        n_blk = x.numel() // 512
        wpb = 4
        grid = (n_blk + wpb - 1) // wpb
        px, pd, py = ctypes.c_uint64(x.data_ptr()), ctypes.c_uint64(d.data_ptr()), ctypes.c_uint64(out.data_ptr())
        pn, pf = ctypes.c_int(n_blk), ctypes.c_int(1 if d.dtype == torch.float16 else 0)
        args = (ctypes.c_void_p * 5)(
            ctypes.addressof(px), ctypes.addressof(pd), ctypes.addressof(py), ctypes.addressof(pn), ctypes.addressof(pf)
        )
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(self._fn_fwht, grid, 1, 1, wpb * 32, 1, 1, 0, stream, args, None)
        if r != 0:
            raise RuntimeError(f"fwht launch failed ({r})")
        return out

    def ternary_mv(self, x, q, s, g, ref, y=None):
        m, k = s.size(0), x.size(-1)
        if y is None:
            y = x.new_empty((*x.shape[:-1], m))
        wpb = 8
        grid = (m + wpb * 2 - 1) // (wpb * 2)
        px, pq, ps, pg = ctypes.c_uint64(x.data_ptr()), ctypes.c_uint64(q.data_ptr()), ctypes.c_uint64(s.data_ptr()), ctypes.c_uint64(g.data_ptr())
        pr, ptl, pel, py = ctypes.c_uint64(ref.data_ptr()), ctypes.c_uint64(self._tlut.data_ptr()), ctypes.c_uint64(self._elut.data_ptr()), ctypes.c_uint64(y.data_ptr())
        pm, pk = ctypes.c_int(m), ctypes.c_int(k)
        args = (ctypes.c_void_p * 10)(
            ctypes.addressof(px), ctypes.addressof(pq), ctypes.addressof(ps), ctypes.addressof(pg),
            ctypes.addressof(pr), ctypes.addressof(ptl), ctypes.addressof(pel),
            ctypes.addressof(py), ctypes.addressof(pm), ctypes.addressof(pk),
        )
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(self._fn_tern, grid, 1, 1, wpb * 32, 1, 1, 0, stream, args, None)
        if r != 0:
            raise RuntimeError(f"ternary_mv launch failed ({r})")
        return y

    def quad_mv(self, x, q, s, y=None):
        m, k = s.size(0), x.size(-1)
        if y is None:
            y = x.new_empty((*x.shape[:-1], m))
        wpb = 1 if m <= 512 else 4
        grid = (m + wpb - 1) // wpb
        px, pq, ps, py = ctypes.c_uint64(x.data_ptr()), ctypes.c_uint64(q.data_ptr()), ctypes.c_uint64(s.data_ptr()), ctypes.c_uint64(y.data_ptr())
        pm, pk = ctypes.c_int(m), ctypes.c_int(k)
        args = (ctypes.c_void_p * 6)(
            ctypes.addressof(px), ctypes.addressof(pq), ctypes.addressof(ps), ctypes.addressof(py),
            ctypes.addressof(pm), ctypes.addressof(pk),
        )
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(self._fn_quad, grid, 1, 1, wpb * 32, 1, 1, 0, stream, args, None)
        if r != 0:
            raise RuntimeError(f"quad_mv launch failed ({r})")
        return y

    def rmsnorm(self, x, w, eps, mode=1, out=None):
        """mode: 0=no weight, 1=multiply w, 2=centered (1 + w)."""
        if out is None:
            out = torch.empty_like(x)
        d = x.size(-1)
        n_rows = x.numel() // d
        threads = 256 if d >= 1024 else 32
        px = ctypes.c_uint64(x.data_ptr())
        pw = ctypes.c_uint64(w.data_ptr() if w is not None else x.data_ptr())
        py = ctypes.c_uint64(out.data_ptr())
        pn, pd, pe, ph = ctypes.c_int(n_rows), ctypes.c_int(d), ctypes.c_float(eps), ctypes.c_int(0 if w is None else mode)
        args = (ctypes.c_void_p * 7)(
            ctypes.addressof(px), ctypes.addressof(pw), ctypes.addressof(py),
            ctypes.addressof(pn), ctypes.addressof(pd), ctypes.addressof(pe), ctypes.addressof(ph),
        )
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(self._fn_rms, n_rows, 1, 1, threads, 1, 1, 0, stream, args, None)
        if r != 0:
            raise RuntimeError(f"rmsnorm launch failed ({r})")
        return out

    def rmsnorm_res(self, x, w, res, eps, mode=2, out=None):
        """mode: 0=no weight, 1=multiply w, 2=centered (1 + w)."""
        if out is None:
            out = torch.empty_like(x)
        d = x.size(-1)
        n_rows = x.numel() // d
        threads = 256 if d >= 1024 else 32
        px = ctypes.c_uint64(x.data_ptr())
        pw = ctypes.c_uint64(w.data_ptr() if w is not None else x.data_ptr())
        pr = ctypes.c_uint64(res.data_ptr())
        py = ctypes.c_uint64(out.data_ptr())
        pn, pd, pe, ph = ctypes.c_int(n_rows), ctypes.c_int(d), ctypes.c_float(eps), ctypes.c_int(0 if w is None else mode)
        args = (ctypes.c_void_p * 8)(
            ctypes.addressof(px), ctypes.addressof(pw), ctypes.addressof(pr), ctypes.addressof(py),
            ctypes.addressof(pn), ctypes.addressof(pd), ctypes.addressof(pe), ctypes.addressof(ph),
        )
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(self._fn_rms_res, n_rows, 1, 1, threads, 1, 1, 0, stream, args, None)
        if r != 0:
            raise RuntimeError(f"rmsnorm_res launch failed ({r})")
        return out

    def sigmoid_mul(self, a, g, out=None):
        if out is None:
            out = torch.empty_like(a)
        n = a.numel()
        threads = 256
        grid = (n + threads - 1) // threads
        pa, pg, py, pn = ctypes.c_uint64(a.data_ptr()), ctypes.c_uint64(g.data_ptr()), ctypes.c_uint64(out.data_ptr()), ctypes.c_int(n)
        args = (ctypes.c_void_p * 4)(ctypes.addressof(pa), ctypes.addressof(pg), ctypes.addressof(py), ctypes.addressof(pn))
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(self._fn_sigmul, grid, 1, 1, threads, 1, 1, 0, stream, args, None)
        if r != 0:
            raise RuntimeError(f"sigmoid_mul launch failed ({r})")
        return out

    def silu_mul(self, g, u, out=None):
        if out is None:
            out = torch.empty_like(g)
        n = g.numel()
        threads = 256
        grid = (n + threads - 1) // threads
        pg, pu, py, pn = ctypes.c_uint64(g.data_ptr()), ctypes.c_uint64(u.data_ptr()), ctypes.c_uint64(out.data_ptr()), ctypes.c_int(n)
        args = (ctypes.c_void_p * 4)(ctypes.addressof(pg), ctypes.addressof(pu), ctypes.addressof(py), ctypes.addressof(pn))
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(self._fn_silumul, grid, 1, 1, threads, 1, 1, 0, stream, args, None)
        if r != 0:
            raise RuntimeError(f"silu_mul launch failed ({r})")
        return out

    def decode_attn_gqa(self, q, k_new, v_new, k_cache, v_cache, pos_ptr, cap, is_sliding, scale=0.08838834764831845, out=None):
        """Fused in-place KV cache write + exact GQA decode attention (no attn_mask / Math SDPA!)."""
        if out is None:
            out = torch.empty((1, 1, 32, 128), device=q.device, dtype=q.dtype)
        pq = ctypes.c_uint64(q.data_ptr())
        pkn = ctypes.c_uint64(k_new.data_ptr())
        pvn = ctypes.c_uint64(v_new.data_ptr())
        pkc = ctypes.c_uint64(k_cache.data_ptr())
        pvc = ctypes.c_uint64(v_cache.data_ptr())
        pp = ctypes.c_uint64(pos_ptr.data_ptr())
        pcap = ctypes.c_int(cap)
        psl = ctypes.c_int(1 if is_sliding else 0)
        psc = ctypes.c_float(scale)
        po = ctypes.c_uint64(out.data_ptr())
        args = (ctypes.c_void_p * 10)(
            ctypes.addressof(pq), ctypes.addressof(pkn), ctypes.addressof(pvn),
            ctypes.addressof(pkc), ctypes.addressof(pvc), ctypes.addressof(pp),
            ctypes.addressof(pcap), ctypes.addressof(psl), ctypes.addressof(psc), ctypes.addressof(po),
        )
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(self._fn_attn, 32, 1, 1, 64, 1, 1, 0, stream, args, None)
        if r != 0:
            raise RuntimeError(f"decode_attn_gqa launch failed ({r})")
        return out


def patch_matrix_forward(model, head, kernels):
    """Monkey-patch chat.Matrix.forward to use fast NVRTC kernels on decode (M=1)."""
    import chat
    from codec import rot
    from packed_ops import linear

    def _fast_forward(self, x):
        k = x.size(-1)
        if (
            x.numel() == k
            and x.dtype == torch.bfloat16
            and (k & 511) == 0
            and (x.data_ptr() & 15) == 0
            and self.d.dtype in (torch.float16, torch.bfloat16)
        ):
            xc = x if x.is_contiguous() else x.contiguous()
            z = kernels.fwht_scale(xc, self.d)
            if self.g is not None and self.r is not None and self.r.dtype == torch.float16:
                return kernels.ternary_mv(z, self.q, self.s, self.g, self.r)
            if self.g is None and self.s.dtype == torch.float16 and (k & 63) == 0:
                return kernels.quad_mv(z, self.q, self.s)
        z = rot(x.float() * self.d.float())
        return linear(z.to(x.dtype), self.q, self.s, self.g, self.r)

    chat.Matrix.forward = _fast_forward
    return True
