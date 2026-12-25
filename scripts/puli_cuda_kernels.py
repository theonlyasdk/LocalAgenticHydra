"""NVRTC-compiled CUDA C kernels for Loyal Puli 1.5 decode, verify, and prefill (zero external SDKs).

Uses PyTorch's bundled nvrtc64_*.dll and Windows nvcuda.dll. Key optimizations for Blackwell sm_120:
  - fwht_scale_512_cu              : warp-shuffle fused (x * d) -> 512-pt FWHT (bf16)
  - fwht_scale_quant_i8_perm       : fused (x * d) -> FWHT-512 -> permuted int8 Xq + Xs + Xsum (1 launch!)
  - ternary_mv_perm                : branchless 16-elem dp4a matvec (~270 GB/s on RTX 5060, cos=0.99997)
  - ternary_imma_w8 / w16          : coalesced INT8 Tensor Core mma.sync.m16n8k32 (1,400-2,000+ GB/s eq!)
  - ternary_expand_i8              : fast ternary -> row-quantized int8 for 150 TFLOPS _int_mm prefill
  - quad_mv_fast / kv_proj_quad    : vectorized uint4 4-bit matvec + fused K/V projection
  - quad_mm_w                      : multi-token 4-bit matmul for speculative verification
  - decode_attn_gqa_splitk_p1/p2   : Split-K GQA decode (zero __syncthreads in loop, 5.7x-7.9x faster)
  - verify_attn_gqa_bf16           : multi-token causal block/ring-buffer GQA attention for W<=16
  - qk_norm_rope_bf16              : fused Q/K RMSNorm + qk_scale + RoPE in 1 launch
  - rmsnorm_bf16 / rmsnorm_res_bf16 / sigmoid_mul_bf16 / silu_mul_bf16 / scale_int32_to_bf16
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
typedef int int32_t;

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
__device__ __forceinline__ uint32_t load_u32_cs_always2(const uint8_t* ptr) {
    const unsigned long long addr = (unsigned long long)ptr;
    const uint32_t shift = (uint32_t)(addr & 3ull) << 3;
    const uint32_t* base = (const uint32_t*)(addr & ~3ull);
    uint32_t lo, hi;
    asm volatile("ld.global.cs.u32 %0, [%1];" : "=r"(lo) : "l"(base));
    asm volatile("ld.global.cs.u32 %0, [%1];" : "=r"(hi) : "l"(base + 1));
    return __funnelshift_r(lo, hi, shift);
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
__device__ __forceinline__ int dp4a(int a, int b, int c) {
    int d;
    asm volatile("dp4a.s32.s32 %0, %1, %2, %3;" : "=r"(d) : "r"(a), "r"(b), "r"(c));
    return d;
}
__device__ __forceinline__ int dp4a_us(uint32_t u, int s, int c) {
    int d;
    asm volatile("dp4a.u32.s32 %0, %1, %2, %3;" : "=r"(d) : "r"(u), "r"(s), "r"(c));
    return d;
}
__device__ __forceinline__ uint4 ld_cs_v4(const uint4* p) {
    uint4 v;
    asm volatile("ld.global.cs.v4.u32 {%0,%1,%2,%3}, [%4];"
                 : "=r"(v.x), "=r"(v.y), "=r"(v.z), "=r"(v.w) : "l"(p));
    return v;
}
__device__ __forceinline__ void mma_m16n8k32_s8(
    int& d0, int& d1, int& d2, int& d3,
    uint32_t a0, uint32_t a1, uint32_t a2, uint32_t a3,
    uint32_t b0, uint32_t b1,
    int c0, int c1, int c2, int c3
) {
    asm volatile(
        "mma.sync.aligned.m16n8k32.row.col.satfinite.s32.s8.s8.s32 "
        "{%0,%1,%2,%3}, {%4,%5,%6,%7}, {%8,%9}, {%10,%11,%12,%13};\n"
        : "=r"(d0), "=r"(d1), "=r"(d2), "=r"(d3)
        : "r"(a0), "r"(a1), "r"(a2), "r"(a3), "r"(b0), "r"(b1),
          "r"(c0), "r"(c1), "r"(c2), "r"(c3)
    );
}
__device__ __forceinline__ uint32_t pack4_gq_fast(uint32_t b4_012, uint32_t gq) {
    uint32_t pos = (b4_012 >> 1) & 0x01010101u;
    uint32_t neg = (~(b4_012 | (b4_012 >> 1))) & 0x01010101u;
    return (pos * gq) | (neg * (256u - gq));
}

// Warp-shuffle fused (x * d) -> 512-point orthonormal Walsh-Hadamard transform (bf16 out).
// Also supports batched T rows (D wraps modulo K_d).
extern "C" __global__ void fwht_scale_512_cu(
    const uint16_t* __restrict__ X,
    const uint16_t* __restrict__ D,
    uint16_t* __restrict__ Y,
    const int n_blocks,
    const int d_blocks,
    const int d_is_fp16
) {
    const int lane = threadIdx.x & 31;
    const int blk = blockIdx.x * (blockDim.x >> 5) + (threadIdx.x >> 5);
    if (blk >= n_blocks) return;
    const int base = blk * 512 + lane * 16;
    const int d_base = (blk % d_blocks) * 512 + lane * 16;

    float v[16];
    #pragma unroll
    for (int i = 0; i < 16; ++i) {
        const float dv = d_is_fp16 ? fp16_to_f32(__ldg(D + d_base + i)) : bf16_to_f32(__ldg(D + d_base + i));
        v[i] = bf16_to_f32(__ldg(X + base + i)) * dv;
    }
    #pragma unroll
    for (int step = 1; step < 16; step <<= 1) {
        #pragma unroll
        for (int i = 0; i < 16; i += step * 2) {
            #pragma unroll
            for (int j = 0; j < step; ++j) {
                float a = v[i + j], b = v[i + j + step];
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
    for (int i = 0; i < 16; ++i) Y[base + i] = f32_to_bf16(v[i] * inv);
}

// FUSED: (x * d) -> FWHT-512 -> per-128 amax -> permuted INT8 Xq + Xs + Xsum in 1 launch!
// Output layout matches (p16 >> (2*t)) & 0x03030303u with ZERO extra DRAM roundtrip.
extern "C" __global__ void fwht_scale_quant_i8_perm(
    const uint16_t* __restrict__ X,
    const uint16_t* __restrict__ D,
    int8_t* __restrict__ Xq,
    float* __restrict__ Xs,
    int* __restrict__ Xsum,
    const int n_blocks,
    const int d_blocks,
    const int d_is_fp16
) {
    const int lane = threadIdx.x & 31;
    const int blk = blockIdx.x * (blockDim.x >> 5) + (threadIdx.x >> 5);
    if (blk >= n_blocks) return;
    const int base = blk * 512 + lane * 16;
    const int d_base = (blk % d_blocks) * 512 + lane * 16;

    float v[16];
    #pragma unroll
    for (int i = 0; i < 16; ++i) {
        const float dv = d_is_fp16 ? fp16_to_f32(__ldg(D + d_base + i)) : bf16_to_f32(__ldg(D + d_base + i));
        v[i] = bf16_to_f32(__ldg(X + base + i)) * dv;
    }
    #pragma unroll
    for (int step = 1; step < 16; step <<= 1) {
        #pragma unroll
        for (int i = 0; i < 16; i += step * 2) {
            #pragma unroll
            for (int j = 0; j < step; ++j) {
                float a = v[i + j], b = v[i + j + step];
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
    // Fold 1/sqrt(512) directly into per-128 scale (zero extra multiplies on v[0..15]!)
    float am = 0.0f;
    #pragma unroll
    for (int i = 0; i < 16; ++i) am = fmaxf(am, fabsf(v[i]));
    #pragma unroll
    for (int off = 4; off > 0; off >>= 1) am = fmaxf(am, __shfl_xor_sync(0xffffffffu, am, off));
    const float inv127 = 0.044194173824159216f / 127.0f;
    const float sc = (am > 0.0f) ? (am * inv127) : 1.0f;
    const float q_mul = (am > 0.0f) ? (127.0f / am) : 0.0f;
    if ((lane & 7) == 0) Xs[blk * 4 + (lane >> 3)] = sc;

    int q[16];
    int sm = 0;
    #pragma unroll
    for (int i = 0; i < 16; ++i) {
        int qi = __float2int_rn(v[i] * q_mul);
        q[i] = qi;
        sm += qi;
    }
    Xsum[blk * 32 + lane] = sm;
    uint32_t w0 = (uint32_t)((q[0] & 255) | ((q[4] & 255) << 8) | ((q[8] & 255) << 16) | ((q[12] & 255) << 24));
    uint32_t w1 = (uint32_t)((q[1] & 255) | ((q[5] & 255) << 8) | ((q[9] & 255) << 16) | ((q[13] & 255) << 24));
    uint32_t w2 = (uint32_t)((q[2] & 255) | ((q[6] & 255) << 8) | ((q[10] & 255) << 16) | ((q[14] & 255) << 24));
    uint32_t w3 = (uint32_t)((q[3] & 255) | ((q[7] & 255) << 8) | ((q[11] & 255) << 16) | ((q[15] & 255) << 24));
    ((uint4*)Xq)[blk * 32 + lane] = make_uint4(w0, w1, w2, w3);
}

// FUSED: (x * d) -> FWHT-512 -> linear INT8 Xq + per-TOKEN scale Xs (for torch._int_mm prefill!)
extern "C" __global__ void fwht_scale_quant_i8_row(
    const uint16_t* __restrict__ X,
    const uint16_t* __restrict__ D,
    int8_t* __restrict__ Xq,
    float* __restrict__ Xs_tok,
    const int T,
    const int K,
    const int d_is_fp16
) {
    // 1 block (256 threads = 8 warps) per token row!
    const int tok = blockIdx.x;
    if (tok >= T) return;
    const int tid = threadIdx.x, warp = tid >> 5, lane = tid & 31;
    const int k_blocks = K >> 9;
    extern __shared__ float s_buf[]; // [K] floats (~80 KB max) -> use bf16 [K] -> 40 KB max!
    uint16_t* s_bf16 = (uint16_t*)s_buf;
    float local_am = 0.0f;
    const uint16_t* xr = X + (size_t)tok * K;
    for (int kb = warp; kb < k_blocks; kb += (blockDim.x >> 5)) {
        const int off = kb * 512 + lane * 16;
        float v[16];
        #pragma unroll
        for (int i = 0; i < 16; ++i) {
            const float dv = d_is_fp16 ? fp16_to_f32(__ldg(D + off + i)) : bf16_to_f32(__ldg(D + off + i));
            v[i] = bf16_to_f32(__ldg(xr + off + i)) * dv;
        }
        #pragma unroll
        for (int step = 1; step < 16; step <<= 1) {
            #pragma unroll
            for (int i = 0; i < 16; i += step * 2) {
                #pragma unroll
                for (int j = 0; j < step; ++j) {
                    float a = v[i + j], b = v[i + j + step];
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
        #pragma unroll
        for (int i = 0; i < 16; ++i) {
            local_am = fmaxf(local_am, fabsf(v[i]));
            s_bf16[off + i] = f32_to_bf16(v[i]);
        }
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) local_am = fmaxf(local_am, __shfl_down_sync(0xffffffffu, local_am, off));
    __shared__ float s_am[8];
    if (lane == 0) s_am[warp] = local_am;
    __syncthreads();
    if (warp == 0) {
        float val = (lane < (blockDim.x >> 5)) ? s_am[lane] : 0.0f;
        #pragma unroll
        for (int off = 4; off > 0; off >>= 1) val = fmaxf(val, __shfl_down_sync(0xffffffffu, val, off));
        if (lane == 0) {
            s_am[0] = (val > 0.0f) ? (127.0f / val) : 0.0f;
            Xs_tok[tok] = (val > 0.0f) ? (val * (0.044194173824159216f / 127.0f)) : 1.0f;
        }
    }
    __syncthreads();
    const float q_mul = s_am[0];
    int8_t* dst = Xq + (size_t)tok * K;
    for (int i = tid; i < K; i += blockDim.x) {
        dst[i] = (int8_t)__float2int_rn(bf16_to_f32(s_bf16[i]) * q_mul);
    }
}

// Fastest W=1 ternary matvec (Permuted-X dp4a + s_exp LUT + UNROLL2, up to 300 GB/s on RTX 5060!)
extern "C" __global__ void ternary_mv_perm(
    const int8_t* __restrict__ Xq,
    const float* __restrict__ Xs,
    const int* __restrict__ Xsum,
    const uint8_t* __restrict__ Q,
    const uint8_t* __restrict__ Scale,
    const uint8_t* __restrict__ Gain,
    const uint16_t* __restrict__ Ref,
    const uint32_t* __restrict__ g_tlut,
    const float* __restrict__ g_exp,
    uint16_t* __restrict__ Y,
    const int M,
    const int K
) {
    __shared__ uint32_t t_lut[256];
    __shared__ float s_exp[256];
    const float g_lut[4] = {0.62f, 0.86f, 1.12f, 1.48f};
    const uint32_t tid = threadIdx.x, nt = blockDim.x;
    for (uint32_t i = tid; i < 256u; i += nt) {
        t_lut[i] = __ldg(g_tlut + i);
        s_exp[i] = __ldg(g_exp + i);
    }
    __syncthreads();
    const uint32_t warp_id = tid >> 5, lane = tid & 31;
    const uint32_t row = blockIdx.x * (nt >> 5) + warp_id;
    if ((int)row >= M) return;
    const uint32_t n_g16 = (uint32_t)K >> 4, ng_s = (uint32_t)K >> 7, ng_g = (uint32_t)K >> 6;
    const uint4* X4 = (const uint4*)Xq;
    const uint8_t* s_row = Scale + (size_t)row * ng_s;
    const uint8_t* g_row = Gain + (size_t)row * ng_g;
    const uint32_t idx_base = row * (uint32_t)K;
    float acc = 0.0f;
    uint32_t g = lane;
    for (; g + 32u < n_g16; g += 64u) {
        const uint32_t idx0 = idx_base + (g << 4), idx1 = idx0 + 512u;
        const uint32_t bi0 = div5_u32(idx0), ld0 = idx0 - bi0 * 5u;
        const uint32_t bi1 = div5_u32(idx1), ld1 = idx1 - bi1 * 5u;
        const uint32_t q4_0 = load_u32_cs_always2(Q + bi0);
        const uint32_t q4_1 = load_u32_cs_always2(Q + bi1);
        const uint4 xv0 = __ldg(X4 + g), xv1 = __ldg(X4 + g + 32u);
        const int xs0 = __ldg(Xsum + g), xs1 = __ldg(Xsum + g + 32u);

        const uint32_t w3_0 = t_lut[q4_0 >> 24];
        const uint32_t p0 = __funnelshift_r(t_lut[q4_0 & 255u] | (t_lut[(q4_0 >> 8) & 255u] << 10) | (t_lut[(q4_0 >> 16) & 255u] << 20) | (w3_0 << 30), w3_0 >> 2, ld0 << 1);
        int d0 = -xs0;
        d0 = dp4a((int)(p0 & 0x03030303u), (int)xv0.x, d0);
        d0 = dp4a((int)((p0 >> 2) & 0x03030303u), (int)xv0.y, d0);
        d0 = dp4a((int)((p0 >> 4) & 0x03030303u), (int)xv0.z, d0);
        d0 = dp4a((int)((p0 >> 6) & 0x03030303u), (int)xv0.w, d0);
        acc += (float)d0 * (s_exp[__ldg(s_row + (g >> 3))] * __ldg(Xs + (g >> 3)) * g_lut[(__ldg(g_row + (g >> 2)) >> ((g & 3u) << 1)) & 3u]);

        const uint32_t w3_1 = t_lut[q4_1 >> 24];
        const uint32_t p1 = __funnelshift_r(t_lut[q4_1 & 255u] | (t_lut[(q4_1 >> 8) & 255u] << 10) | (t_lut[(q4_1 >> 16) & 255u] << 20) | (w3_1 << 30), w3_1 >> 2, ld1 << 1);
        int d1 = -xs1;
        d1 = dp4a((int)(p1 & 0x03030303u), (int)xv1.x, d1);
        d1 = dp4a((int)((p1 >> 2) & 0x03030303u), (int)xv1.y, d1);
        d1 = dp4a((int)((p1 >> 4) & 0x03030303u), (int)xv1.z, d1);
        d1 = dp4a((int)((p1 >> 6) & 0x03030303u), (int)xv1.w, d1);
        const uint32_t g1 = g + 32u;
        acc += (float)d1 * (s_exp[__ldg(s_row + (g1 >> 3))] * __ldg(Xs + (g1 >> 3)) * g_lut[(__ldg(g_row + (g1 >> 2)) >> ((g1 & 3u) << 1)) & 3u]);
    }
    if (g < n_g16) {
        const uint32_t idx = idx_base + (g << 4), bi = div5_u32(idx), ld = idx - bi * 5u;
        const uint32_t q4 = load_u32_cs_always2(Q + bi);
        const uint32_t w3 = t_lut[q4 >> 24];
        const uint32_t p16 = __funnelshift_r(t_lut[q4 & 255u] | (t_lut[(q4 >> 8) & 255u] << 10) | (t_lut[(q4 >> 16) & 255u] << 20) | (w3 << 30), w3 >> 2, ld << 1);
        const uint4 xv = __ldg(X4 + g);
        int d = -__ldg(Xsum + g);
        d = dp4a((int)(p16 & 0x03030303u), (int)xv.x, d);
        d = dp4a((int)((p16 >> 2) & 0x03030303u), (int)xv.y, d);
        d = dp4a((int)((p16 >> 4) & 0x03030303u), (int)xv.z, d);
        d = dp4a((int)((p16 >> 6) & 0x03030303u), (int)xv.w, d);
        acc += (float)d * (s_exp[__ldg(s_row + (g >> 3))] * __ldg(Xs + (g >> 3)) * g_lut[(__ldg(g_row + (g >> 2)) >> ((g & 3u) << 1)) & 3u]);
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) acc += __shfl_down_sync(0xffffffffu, acc, off);
    if (lane == 0) Y[row] = f32_to_bf16(acc * fp16_to_f32(__ldg(Ref + row)));
}

// 100%-COALESCED INT8 Tensor Core mma.sync.m16n8k32 for speculative verify (W<=8 and W<=16)!
// Bank-conflict-free stride=33, keeps registers low (~56-68 regs), 1,400-2,000+ GB/s equivalent!
template<int W_CAP>
__device__ __forceinline__ void imma_coal_w_impl(
    const int8_t* __restrict__ Xq,
    const float* __restrict__ Xs,
    const uint8_t* __restrict__ Q,
    const uint8_t* __restrict__ Scale,
    const uint8_t* __restrict__ Gain,
    const uint16_t* __restrict__ Ref,
    const uint32_t* __restrict__ g_tlut,
    uint16_t* __restrict__ Y,
    const int M,
    const int K,
    const int W_act
) {
    constexpr int NB = 32;
    constexpr int ST = 33;
    extern __shared__ uint8_t smem[];
    __shared__ uint32_t t_lut[256];
    const uint32_t tid = threadIdx.x, nt = blockDim.x;
    const uint32_t wpb = nt >> 5, warp_id = tid >> 5, lane = tid & 31;
    for (uint32_t i = tid; i < 256u; i += nt) t_lut[i] = __ldg(g_tlut + i);
    __syncthreads();

    const uint32_t row_base = (blockIdx.x * wpb + warp_id) * 16u;
    if ((int)row_base >= M) return;

    uint32_t* s_p16 = ((uint32_t*)smem) + warp_id * (16 * ST);
    uint8_t*  s_gq  = (smem + wpb * 16 * ST * 4) + warp_id * (16 * ST);

    const uint32_t ng_s = (uint32_t)K >> 7, ng_g = (uint32_t)K >> 6, n_g16 = (uint32_t)K >> 4;
    const int grp_id = (int)(lane >> 2), t = (int)(lane & 3);
    const int r_lo = (int)row_base + grp_id, r_hi = r_lo + 8;
    const uint32_t gq_lut[4] = {53u, 73u, 95u, 126u};
    const float inv_gq = 1.0f / 85.14f;

    float f0a=0,f1a=0,f2a=0,f3a=0, f0b=0,f1b=0,f2b=0,f3b=0;
    const int n0_ok = (grp_id < W_act);
    const int n1_ok = (W_CAP == 16) && ((grp_id + 8) < W_act);
    const int8_t* xba = Xq + (size_t)(n0_ok ? grp_id : 0) * K;
    const int8_t* xbb = (W_CAP == 16) ? (Xq + (size_t)(n1_ok ? (grp_id + 8) : 0) * K) : nullptr;
    const float* xsa = Xs + (size_t)(n0_ok ? grp_id : 0) * ng_s;
    const float* xsb = (W_CAP == 16) ? (Xs + (size_t)(n1_ok ? (grp_id + 8) : 0) * ng_s) : nullptr;

    const uint32_t n_iters = n_g16 / NB;
    for (uint32_t it = 0; it < n_iters; ++it) {
        const uint32_t g0 = it * NB;
        const uint32_t g = g0 + lane;
        #pragma unroll
        for (int r = 0; r < 16; ++r) {
            const uint32_t row = row_base + (uint32_t)r;
            const uint32_t idx = row * (uint32_t)K + (g << 4);
            const uint32_t bi = div5_u32(idx), ld = idx - bi * 5u;
            const uint32_t q4 = load_u32_cs_always2(Q + bi);
            const uint32_t w0 = t_lut[q4 & 0xffu], w1 = t_lut[(q4 >> 8) & 0xffu];
            const uint32_t w2 = t_lut[(q4 >> 16) & 0xffu], w3 = t_lut[q4 >> 24];
            const uint32_t p16 = __funnelshift_r(w0 | (w1 << 10) | (w2 << 20) | (w3 << 30), w3 >> 2, ld << 1);
            const uint32_t gq = gq_lut[(__ldg(Gain + (size_t)row * ng_g + (g >> 2)) >> ((g & 3u) << 1)) & 3u];
            s_p16[r * ST + lane] = p16;
            s_gq[r * ST + lane] = (uint8_t)gq;
        }
        __syncwarp();

        #pragma unroll
        for (int cb = 0; cb < 4; ++cb) {
            const uint32_t b128 = (g0 >> 3) + (uint32_t)cb;
            const float sc_r0 = exp2f(((float)__ldg(Scale + (size_t)r_lo * ng_s + b128) - 128.0f) * 0.041666666666666664f) * inv_gq;
            const float sc_r1 = exp2f(((float)__ldg(Scale + (size_t)r_hi * ng_s + b128) - 128.0f) * 0.041666666666666664f) * inv_gq;
            const uint32_t k_blk = b128 << 7;
            int ca0=0,ca1=0,ca2=0,ca3=0, cb0=0,cb1=0,cb2=0,cb3=0;
            const uint32_t sh = (uint32_t)(t * 2);
            #pragma unroll
            for (int s32 = 0; s32 < 4; ++s32) {
                const uint32_t gl = (uint32_t)(cb * 8 + s32 * 2);
                const uint32_t gh = gl + 1u;
                const uint32_t a0 = pack4_gq_fast((s_p16[grp_id * ST + gl] >> sh) & 0x03030303u, (uint32_t)s_gq[grp_id * ST + gl]);
                const uint32_t a1 = pack4_gq_fast((s_p16[(grp_id + 8) * ST + gl] >> sh) & 0x03030303u, (uint32_t)s_gq[(grp_id + 8) * ST + gl]);
                const uint32_t a2 = pack4_gq_fast((s_p16[grp_id * ST + gh] >> sh) & 0x03030303u, (uint32_t)s_gq[grp_id * ST + gh]);
                const uint32_t a3 = pack4_gq_fast((s_p16[(grp_id + 8) * ST + gh] >> sh) & 0x03030303u, (uint32_t)s_gq[(grp_id + 8) * ST + gh]);
                const uint32_t col0 = k_blk + (uint32_t)s32 * 32u + (uint32_t)(t * 4);
                mma_m16n8k32_s8(ca0,ca1,ca2,ca3, a0,a1,a2,a3, __ldg((const uint32_t*)(xba+col0)), __ldg((const uint32_t*)(xba+col0+16u)), ca0,ca1,ca2,ca3);
                if (W_CAP == 16) {
                    mma_m16n8k32_s8(cb0,cb1,cb2,cb3, a0,a1,a2,a3, __ldg((const uint32_t*)(xbb+col0)), __ldg((const uint32_t*)(xbb+col0+16u)), cb0,cb1,cb2,cb3);
                }
            }
            const float xa = __ldg(xsa + b128);
            f0a += (float)ca0 * (sc_r0 * __shfl_sync(0xffffffffu, xa, (t*2)*4));
            f1a += (float)ca1 * (sc_r0 * __shfl_sync(0xffffffffu, xa, (t*2+1)*4));
            f2a += (float)ca2 * (sc_r1 * __shfl_sync(0xffffffffu, xa, (t*2)*4));
            f3a += (float)ca3 * (sc_r1 * __shfl_sync(0xffffffffu, xa, (t*2+1)*4));
            if (W_CAP == 16) {
                const float xb = __ldg(xsb + b128);
                f0b += (float)cb0 * (sc_r0 * __shfl_sync(0xffffffffu, xb, (t*2)*4));
                f1b += (float)cb1 * (sc_r0 * __shfl_sync(0xffffffffu, xb, (t*2+1)*4));
                f2b += (float)cb2 * (sc_r1 * __shfl_sync(0xffffffffu, xb, (t*2)*4));
                f3b += (float)cb3 * (sc_r1 * __shfl_sync(0xffffffffu, xb, (t*2+1)*4));
            }
        }
        __syncwarp();
    }
    const float rv0 = fp16_to_f32(__ldg(Ref + r_lo)), rv1 = fp16_to_f32(__ldg(Ref + r_hi));
    if (t * 2 < W_act) {
        Y[(size_t)(t*2)*M + r_lo] = f32_to_bf16(f0a * rv0);
        Y[(size_t)(t*2)*M + r_hi] = f32_to_bf16(f2a * rv1);
    }
    if (t * 2 + 1 < W_act) {
        Y[(size_t)(t*2+1)*M + r_lo] = f32_to_bf16(f1a * rv0);
        Y[(size_t)(t*2+1)*M + r_hi] = f32_to_bf16(f3a * rv1);
    }
    if (W_CAP == 16) {
        if (t * 2 + 8 < W_act) {
            Y[(size_t)(t*2+8)*M + r_lo] = f32_to_bf16(f0b * rv0);
            Y[(size_t)(t*2+8)*M + r_hi] = f32_to_bf16(f2b * rv1);
        }
        if (t * 2 + 9 < W_act) {
            Y[(size_t)(t*2+9)*M + r_lo] = f32_to_bf16(f1b * rv0);
            Y[(size_t)(t*2+9)*M + r_hi] = f32_to_bf16(f3b * rv1);
        }
    }
}

extern "C" __global__ void ternary_imma_w8(
    const int8_t* Xq, const float* Xs, const uint8_t* Q, const uint8_t* S, const uint8_t* G,
    const uint16_t* R, const uint32_t* tl, uint16_t* Y, int M, int K, int W_act
) { imma_coal_w_impl<8>(Xq, Xs, Q, S, G, R, tl, Y, M, K, W_act); }

extern "C" __global__ void ternary_imma_w16(
    const int8_t* Xq, const float* Xs, const uint8_t* Q, const uint8_t* S, const uint8_t* G,
    const uint16_t* R, const uint32_t* tl, uint16_t* Y, int M, int K, int W_act
) { imma_coal_w_impl<16>(Xq, Xs, Q, S, G, R, tl, Y, M, K, W_act); }

// Prepacked NB=32 IMMA W<=8 (wins +42% on M<=4096 attention q/gate/o projections: 0.0446 ms!)
extern "C" __global__ void ternary_imma_prepack_w8(
    const int8_t* __restrict__ Xq, const float* __restrict__ Xs,
    const uint8_t* __restrict__ Q, const uint8_t* __restrict__ Scale,
    const uint8_t* __restrict__ Gain, const uint16_t* __restrict__ Ref,
    const uint32_t* __restrict__ g_tlut, const float* __restrict__ g_exp,
    uint16_t* __restrict__ Y, const int M, const int K, const int W_act
) {
    constexpr int NB = 32;
    constexpr int ST = 33;
    extern __shared__ uint8_t smem[];
    __shared__ uint32_t t_lut[256];
    __shared__ float s_exp[256];
    const uint32_t tid = threadIdx.x, nt = blockDim.x, wpb = nt >> 5, warp_id = tid >> 5, lane = tid & 31;
    for (uint32_t i = tid; i < 256u; i += nt) { t_lut[i] = __ldg(g_tlut + i); s_exp[i] = __ldg(g_exp + i); }
    __syncthreads();
    const uint32_t row_base = (blockIdx.x * wpb + warp_id) * 16u;
    if ((int)row_base >= M) return;
    uint32_t* s_a = ((uint32_t*)smem) + warp_id * (4 * 16 * ST);
    const uint32_t ng_s = (uint32_t)K >> 7, ng_g = (uint32_t)K >> 6, n_g16 = (uint32_t)K >> 4;
    const int grp_id = (int)(lane >> 2), t = (int)(lane & 3);
    const int r_lo = (int)row_base + grp_id, r_hi = r_lo + 8;
    const uint32_t gq_lut[4] = {53u, 73u, 95u, 126u};
    const float inv_gq = 1.0f / 85.14f;
    float f0=0, f1=0, f2=0, f3=0;
    const int8_t* xb = Xq + (size_t)(grp_id < W_act ? grp_id : 0) * K;
    const float* xsb = Xs + (size_t)(grp_id < W_act ? grp_id : 0) * ng_s;

    for (uint32_t g0 = 0; g0 < n_g16; g0 += NB) {
        const uint32_t g = g0 + lane;
        #pragma unroll
        for (int r = 0; r < 16; ++r) {
            const uint32_t row = row_base + (uint32_t)r;
            const uint32_t idx = row * (uint32_t)K + (g << 4);
            const uint32_t bi = div5_u32(idx), ld = idx - bi * 5u;
            const uint32_t q4 = load_u32_cs_always2(Q + bi);
            const uint32_t w3 = t_lut[q4 >> 24];
            const uint32_t p16 = __funnelshift_r(t_lut[q4 & 255u] | (t_lut[(q4 >> 8) & 255u] << 10) | (t_lut[(q4 >> 16) & 255u] << 20) | (w3 << 30), w3 >> 2, ld << 1);
            const uint32_t gq = gq_lut[(__ldg(Gain + (size_t)row * ng_g + (g >> 2)) >> ((g & 3u) << 1)) & 3u];
            const uint32_t base_s = (uint32_t)r * ST + lane;
            s_a[0 * 16 * ST + base_s] = pack4_gq_fast(p16 & 0x03030303u, gq);
            s_a[1 * 16 * ST + base_s] = pack4_gq_fast((p16 >> 2) & 0x03030303u, gq);
            s_a[2 * 16 * ST + base_s] = pack4_gq_fast((p16 >> 4) & 0x03030303u, gq);
            s_a[3 * 16 * ST + base_s] = pack4_gq_fast((p16 >> 6) & 0x03030303u, gq);
        }
        __syncwarp();
        const uint32_t* st_p = s_a + (uint32_t)t * (16 * ST);
        #pragma unroll
        for (int cb = 0; cb < 4; ++cb) {
            const uint32_t b128 = (g0 >> 3) + (uint32_t)cb;
            const float sc_r0 = s_exp[__ldg(Scale + (size_t)r_lo * ng_s + b128)] * inv_gq;
            const float sc_r1 = s_exp[__ldg(Scale + (size_t)r_hi * ng_s + b128)] * inv_gq;
            const uint32_t k_blk = b128 << 7;
            int c0=0, c1=0, c2=0, c3=0;
            #pragma unroll
            for (int s32 = 0; s32 < 4; ++s32) {
                const uint32_t gl = (uint32_t)(cb * 8 + s32 * 2), gh = gl + 1u;
                const uint32_t col0 = k_blk + (uint32_t)s32 * 32u + (uint32_t)(t * 4);
                mma_m16n8k32_s8(c0, c1, c2, c3,
                    st_p[grp_id * ST + gl], st_p[(grp_id + 8) * ST + gl],
                    st_p[grp_id * ST + gh], st_p[(grp_id + 8) * ST + gh],
                    __ldg((const uint32_t*)(xb + col0)), __ldg((const uint32_t*)(xb + col0 + 16u)),
                    c0, c1, c2, c3);
            }
            const float xa = __ldg(xsb + b128);
            f0 += (float)c0 * (sc_r0 * __shfl_sync(0xffffffffu, xa, (t*2)*4));
            f1 += (float)c1 * (sc_r0 * __shfl_sync(0xffffffffu, xa, (t*2+1)*4));
            f2 += (float)c2 * (sc_r1 * __shfl_sync(0xffffffffu, xa, (t*2)*4));
            f3 += (float)c3 * (sc_r1 * __shfl_sync(0xffffffffu, xa, (t*2+1)*4));
        }
        __syncwarp();
    }
    const float rv0 = fp16_to_f32(__ldg(Ref + r_lo)), rv1 = fp16_to_f32(__ldg(Ref + r_hi));
    if (t * 2 < W_act) { Y[(size_t)(t*2)*M + r_lo] = f32_to_bf16(f0*rv0); Y[(size_t)(t*2)*M + r_hi] = f32_to_bf16(f2*rv1); }
    if (t * 2 + 1 < W_act) { Y[(size_t)(t*2+1)*M + r_lo] = f32_to_bf16(f1*rv0); Y[(size_t)(t*2+1)*M + r_hi] = f32_to_bf16(f3*rv1); }
}

// Fast exact ternary -> per-row INT8 expand for 150 TFLOPS torch._int_mm prefill!
// Uses p16 (0,1,2) directly -> zero t4 extraction bugs!
extern "C" __global__ void ternary_expand_i8(
    const uint8_t* __restrict__ Q,
    const uint8_t* __restrict__ Scale,
    const uint8_t* __restrict__ Gain,
    const uint16_t* __restrict__ Ref,
    const uint32_t* __restrict__ g_tlut,
    int8_t* __restrict__ W_i8,
    float* __restrict__ W_scale,
    const int row_off,
    const int M_tile,
    const int K
) {
    __shared__ uint32_t t_lut[256];
    const uint32_t tid = threadIdx.x, nt = blockDim.x;
    for (uint32_t i = tid; i < 256u; i += nt) t_lut[i] = __ldg(g_tlut + i);
    __syncthreads();

    const uint32_t warp_id = tid >> 5, lane = tid & 31;
    const uint32_t r_loc = blockIdx.x * (nt >> 5) + warp_id;
    if ((int)r_loc >= M_tile) return;
    const uint32_t row = (uint32_t)row_off + r_loc;
    const uint32_t ng_s = (uint32_t)K >> 7, ng_g = (uint32_t)K >> 6, n_g16 = (uint32_t)K >> 4;
    const uint8_t* s_row = Scale + (size_t)row * ng_s;
    const uint8_t* g_row = Gain + (size_t)row * ng_g;

    uint32_t smax = 0u;
    for (uint32_t i = lane; i < ng_s; i += 32u) smax = max(smax, (uint32_t)__ldg(s_row + i));
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) smax = max(smax, __shfl_xor_sync(0xffffffffu, smax, off));
    const float max_w = exp2f(((float)smax - 128.0f) * 0.041666666666666664f) * 1.48f;
    const float inv_q = (max_w > 0.0f) ? (127.0f / max_w) : 0.0f;
    if (lane == 0) W_scale[r_loc] = (max_w / 127.0f) * fp16_to_f32(__ldg(Ref + row));

    uint4* dst = (uint4*)(W_i8 + (size_t)r_loc * K);
    const uint32_t idx_base = row * (uint32_t)K;
    for (uint32_t g = lane; g < n_g16; g += 32u) {
        const uint32_t idx = idx_base + (g << 4);
        const uint32_t bi = div5_u32(idx), ld = idx - bi * 5u;
        const uint32_t q4 = load_u32_cs_always2(Q + bi);
        const uint32_t w0 = t_lut[q4 & 0xffu], w1 = t_lut[(q4 >> 8) & 0xffu];
        const uint32_t w2 = t_lut[(q4 >> 16) & 0xffu], w3 = t_lut[q4 >> 24];
        const uint32_t p16 = __funnelshift_r(w0 | (w1 << 10) | (w2 << 20) | (w3 << 30), w3 >> 2, ld << 1);
        const float sc = exp2f(((float)__ldg(s_row + (g >> 3)) - 128.0f) * 0.041666666666666664f);
        const float a = gain_val((__ldg(g_row + (g >> 2)) >> ((g & 3u) << 1)) & 3u);
        const uint32_t qv = (uint32_t)min(127, max(0, __float2int_rn(sc * a * inv_q)));
        // Pack 16 trits linearly using pack4_gq_fast on bits (0,2,4,6), (8,10,12,14), ...
        const uint32_t u0 = pack4_gq_fast((p16 & 0x3u) | ((p16 & 0xcu) << 6) | ((p16 & 0x30u) << 12) | ((p16 & 0xc0u) << 18), qv);
        const uint32_t t1 = p16 >> 8;
        const uint32_t u1 = pack4_gq_fast((t1 & 0x3u) | ((t1 & 0xcu) << 6) | ((t1 & 0x30u) << 12) | ((t1 & 0xc0u) << 18), qv);
        const uint32_t t2 = p16 >> 16;
        const uint32_t u2 = pack4_gq_fast((t2 & 0x3u) | ((t2 & 0xcu) << 6) | ((t2 & 0x30u) << 12) | ((t2 & 0xc0u) << 18), qv);
        const uint32_t t3 = p16 >> 24;
        const uint32_t u3 = pack4_gq_fast((t3 & 0x3u) | ((t3 & 0xcu) << 6) | ((t3 & 0x30u) << 12) | ((t3 & 0xc0u) << 18), qv);
        dst[g] = make_uint4(u0, u1, u2, u3);
    }
}

// Strided 2D epilogue: int32 [T, M_tile] * x_scale[T] * w_scale[M_tile] -> bf16 [T, M_full] at col row_off.
// Eliminates integer division (i / M) and eliminates out[:, row_off:].copy_(tmp)!
extern "C" __global__ void scale_i32_to_bf16(
    const int32_t* __restrict__ Acc,
    const float* __restrict__ Xs_tok,
    const float* __restrict__ Ws_row,
    uint16_t* __restrict__ Y,
    const int T,
    const int M_tile,
    const int M_full,
    const int col_off
) {
    const int c = blockIdx.x * blockDim.x + threadIdx.x;
    const int r = blockIdx.y;
    if (c >= M_tile || r >= T) return;
    Y[(size_t)r * M_full + col_off + c] = f32_to_bf16((float)Acc[(size_t)r * M_tile + c] * Xs_tok[r] * Ws_row[c]);
}

// Vectorized 4-bit quad matvec (lm_head, k_proj, v_proj) with uint4 streaming!
extern "C" __global__ void quad_mv_fast(
    const uint16_t* __restrict__ X,
    const uint8_t* __restrict__ Q,
    const uint16_t* __restrict__ Scale,
    uint16_t* __restrict__ Y,
    const int M,
    const int K
) {
    const uint32_t warp_id = threadIdx.x >> 5, lane = threadIdx.x & 31;
    const uint32_t row = blockIdx.x * (blockDim.x >> 5) + warp_id;
    if ((int)row >= M) return;
    const uint32_t kb = (uint32_t)K >> 1;
    const uint32_t s_row = row * ((uint32_t)K >> 6);
    const uint8_t* qp = Q + (size_t)row * kb;
    const bool al16 = ((((unsigned long long)qp) & 15ull) == 0ull) && ((kb & 15u) == 0u);
    float acc = 0.0f;
    if (al16) {
        const uint32_t n16 = kb >> 4;
        for (uint32_t j = lane; j < n16; j += 32u) {
            uint4 w4;
            asm volatile("ld.global.cs.v4.u32 {%0,%1,%2,%3}, [%4];"
                         : "=r"(w4.x), "=r"(w4.y), "=r"(w4.z), "=r"(w4.w) : "l"(((const uint4*)qp) + j));
            const uint32_t c = j << 5; // 32 weights
            const float sc = fp16_to_f32(__ldg(Scale + s_row + (c >> 6)));
            const uint32_t ws[4] = {w4.x, w4.y, w4.z, w4.w};
            float loc = 0.0f;
            #pragma unroll
            for (int u = 0; u < 4; ++u) {
                const uint32_t w = ws[u];
                const uint4 xv0 = __ldg((const uint4*)(X + c + u * 8));
                const uint32_t xw[4] = {xv0.x, xv0.y, xv0.z, xv0.w};
                #pragma unroll
                for (int p = 0; p < 4; ++p) {
                    const float x0 = bf16_to_f32(xw[p] & 0xffffu);
                    const float x1 = bf16_to_f32(xw[p] >> 16);
                    loc += ((float)((w >> (p * 8)) & 15u) - 7.5f) * x0
                         + ((float)((w >> (p * 8 + 4)) & 15u) - 7.5f) * x1;
                }
            }
            acc += loc * sc;
        }
    } else {
        const uint32_t n32 = kb >> 2;
        const bool aligned = (((unsigned long long)qp) & 3ull) == 0ull;
        for (uint32_t j = lane; j < n32; j += 32u) {
            const uint32_t w = aligned ? __ldg(((const uint32_t*)qp) + j) : load_u32_unaligned(qp + (j << 2));
            const uint32_t c = j << 3;
            const float sc = fp16_to_f32(__ldg(Scale + s_row + (c >> 6)));
            float loc = 0.0f;
            #pragma unroll
            for (int p = 0; p < 8; ++p) loc += ((float)((w >> (p * 4)) & 15u) - 7.5f) * bf16_to_f32(__ldg(X + c + p));
            acc += loc * sc;
        }
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) acc += __shfl_down_sync(0xffffffffu, acc, off);
    if (lane == 0) Y[row] = f32_to_bf16(acc);
}

// High-bandwidth vectorized uint4 multi-token 4-bit quad matmul (W<=4, W<=8, W<=16).
// Fixes register spill of dynamic float acc[16] -> hits ~350-400 GB/s on lm_head!
template<int W_CAP>
__device__ __forceinline__ void quad_mm_w_impl(
    const uint16_t* __restrict__ X,
    const uint8_t* __restrict__ Q,
    const uint16_t* __restrict__ Scale,
    uint16_t* __restrict__ Y,
    const int M,
    const int K,
    const int W
) {
    const uint32_t warp_id = threadIdx.x >> 5, lane = threadIdx.x & 31;
    const uint32_t row = blockIdx.x * (blockDim.x >> 5) + warp_id;
    if ((int)row >= M) return;
    const uint32_t kb = (uint32_t)K >> 1;
    const uint32_t s_row = row * ((uint32_t)K >> 6);
    const uint8_t* qp = Q + (size_t)row * kb;
    const bool al16 = ((((unsigned long long)qp) & 15ull) == 0ull) && ((kb & 15u) == 0u);
    float acc[W_CAP];
    #pragma unroll
    for (int t = 0; t < W_CAP; ++t) acc[t] = 0.0f;

    if (al16) {
        const uint32_t n16 = kb >> 4;
        for (uint32_t j = lane; j < n16; j += 32u) {
            uint4 w4;
            asm volatile("ld.global.cs.v4.u32 {%0,%1,%2,%3}, [%4];"
                         : "=r"(w4.x), "=r"(w4.y), "=r"(w4.z), "=r"(w4.w) : "l"(((const uint4*)qp) + j));
            const uint32_t c = j << 5;
            const float sc = fp16_to_f32(__ldg(Scale + s_row + (c >> 6)));
            const uint32_t ws[4] = {w4.x, w4.y, w4.z, w4.w};
            #pragma unroll
            for (int u = 0; u < 4; ++u) {
                const uint32_t w = ws[u];
                const uint32_t cu = c + (uint32_t)(u * 8);
                float wf[8];
                #pragma unroll
                for (int p = 0; p < 8; ++p) wf[p] = ((float)((w >> (p * 4)) & 15u) - 7.5f) * sc;
                #pragma unroll
                for (int t = 0; t < W_CAP; ++t) {
                    if (t < W) {
                        const uint4 xv = __ldg((const uint4*)(X + (size_t)t * K + cu));
                        acc[t] += wf[0] * bf16_to_f32(xv.x & 0xffffu) + wf[1] * bf16_to_f32(xv.x >> 16)
                                + wf[2] * bf16_to_f32(xv.y & 0xffffu) + wf[3] * bf16_to_f32(xv.y >> 16)
                                + wf[4] * bf16_to_f32(xv.z & 0xffffu) + wf[5] * bf16_to_f32(xv.z >> 16)
                                + wf[6] * bf16_to_f32(xv.w & 0xffffu) + wf[7] * bf16_to_f32(xv.w >> 16);
                    }
                }
            }
        }
    } else {
        const uint32_t n32 = kb >> 2;
        const bool aligned = (((unsigned long long)qp) & 3ull) == 0ull;
        for (uint32_t j = lane; j < n32; j += 32u) {
            const uint32_t w = aligned ? __ldg(((const uint32_t*)qp) + j) : load_u32_unaligned(qp + (j << 2));
            const uint32_t c = j << 3;
            const float sc = fp16_to_f32(__ldg(Scale + s_row + (c >> 6)));
            float wf[8];
            #pragma unroll
            for (int p = 0; p < 8; ++p) wf[p] = ((float)((w >> (p * 4)) & 15u) - 7.5f) * sc;
            #pragma unroll
            for (int t = 0; t < W_CAP; ++t) {
                if (t < W) {
                    const uint4 xv = __ldg((const uint4*)(X + (size_t)t * K + c));
                    acc[t] += wf[0] * bf16_to_f32(xv.x & 0xffffu) + wf[1] * bf16_to_f32(xv.x >> 16)
                            + wf[2] * bf16_to_f32(xv.y & 0xffffu) + wf[3] * bf16_to_f32(xv.y >> 16)
                            + wf[4] * bf16_to_f32(xv.z & 0xffffu) + wf[5] * bf16_to_f32(xv.z >> 16)
                            + wf[6] * bf16_to_f32(xv.w & 0xffffu) + wf[7] * bf16_to_f32(xv.w >> 16);
                }
            }
        }
    }
    #pragma unroll
    for (int t = 0; t < W_CAP; ++t) {
        if (t < W) {
            float v = acc[t];
            #pragma unroll
            for (int off = 16; off > 0; off >>= 1) v += __shfl_down_sync(0xffffffffu, v, off);
            if (lane == 0) Y[(size_t)t * M + row] = f32_to_bf16(v);
        }
    }
}

extern "C" __global__ void quad_mm_w4(const uint16_t* X, const uint8_t* Q, const uint16_t* S, uint16_t* Y, int M, int K, int W) {
    quad_mm_w_impl<4>(X, Q, S, Y, M, K, W);
}
extern "C" __global__ void quad_mm_w8(const uint16_t* X, const uint8_t* Q, const uint16_t* S, uint16_t* Y, int M, int K, int W) {
    quad_mm_w_impl<8>(X, Q, S, Y, M, K, W);
}
extern "C" __global__ void quad_mm_w16(const uint16_t* X, const uint8_t* Q, const uint16_t* S, uint16_t* Y, int M, int K, int W) {
    quad_mm_w_impl<16>(X, Q, S, Y, M, K, W);
}

// Quantize bf16 X [W, K] -> INT8 Xq_evod (even bytes then odd bytes per 8 weights) + per-64 Xs & Xsum.
extern "C" __global__ void quant_x_i8_g64_evod(
    const uint16_t* __restrict__ X, int8_t* __restrict__ Xq, float* __restrict__ Xs, int* __restrict__ Xsum, const int total_g64
) {
    const int grp = blockIdx.x * (blockDim.x >> 5) + (threadIdx.x >> 5);
    if (grp >= total_g64) return;
    const int lane = threadIdx.x & 31, base = grp * 64 + lane * 2;
    float v0 = bf16_to_f32(__ldg(X + base)), v1 = bf16_to_f32(__ldg(X + base + 1));
    float am = fmaxf(fabsf(v0), fabsf(v1));
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) am = fmaxf(am, __shfl_xor_sync(0xffffffffu, am, off));
    const float sc = (am > 0.0f) ? (am / 127.0f) : 1.0f, inv = (am > 0.0f) ? (127.0f / am) : 0.0f;
    int q0 = __float2int_rn(v0 * inv), q1 = __float2int_rn(v1 * inv), sm = q0 + q1;
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) sm += __shfl_down_sync(0xffffffffu, sm, off);
    if (lane == 0) { Xs[grp] = sc; Xsum[grp] = sm; }
    int sub = lane & 3, g8 = lane >> 2;
    uint32_t ev_w = ((uint32_t)(q0 & 255)) << (sub * 8), od_w = ((uint32_t)(q1 & 255)) << (sub * 8);
    #pragma unroll
    for (int off = 2; off > 0; off >>= 1) {
        ev_w |= __shfl_xor_sync(0xffffffffu, ev_w, off);
        od_w |= __shfl_xor_sync(0xffffffffu, od_w, off);
    }
    if (sub == 0) {
        ((uint32_t*)Xq)[grp * 16 + g8 * 2] = ev_w;
        ((uint32_t*)Xq)[grp * 16 + g8 * 2 + 1] = od_w;
    }
}

// High-bandwidth dp4a 4-bit quad matmul with R=2 row reuse of Xq_evod (lm_head W=5: 2.07 ms = 345.7 GB/s!).
template<int W_CAP, int R_PER_WARP>
__device__ __forceinline__ void quad_dp4a_hoist_impl(
    const int8_t* __restrict__ Xq_evod, const float* __restrict__ Xs, const int* __restrict__ Xsum,
    const uint8_t* __restrict__ Q, const uint16_t* __restrict__ Scale, uint16_t* __restrict__ Y,
    const int M, const int K, const int W
) {
    const uint32_t warp = threadIdx.x >> 5, lane = threadIdx.x & 31;
    const uint32_t row0 = (blockIdx.x * (blockDim.x >> 5) + warp) * R_PER_WARP;
    if ((int)row0 >= M) return;
    const uint32_t kb = (uint32_t)K >> 1, ng64 = (uint32_t)K >> 6;
    float acc[R_PER_WARP][W_CAP];
    #pragma unroll
    for (int r = 0; r < R_PER_WARP; ++r)
        #pragma unroll
        for (int t = 0; t < W_CAP; ++t) acc[r][t] = 0.0f;
    for (uint32_t g64 = lane; g64 < ng64; g64 += 32u) {
        uint32_t lo[R_PER_WARP][8], hi[R_PER_WARP][8];
        float sc[R_PER_WARP];
        #pragma unroll
        for (int r = 0; r < R_PER_WARP; ++r) {
            const uint32_t row = row0 + (uint32_t)r;
            if ((int)row < M) {
                const uint4* Q4 = (const uint4*)(Q + (size_t)row * kb) + g64 * 2u;
                const uint4 w0 = ld_cs_v4(Q4), w1 = ld_cs_v4(Q4 + 1u);
                const uint32_t ws[8] = {w0.x, w0.y, w0.z, w0.w, w1.x, w1.y, w1.z, w1.w};
                #pragma unroll
                for (int u = 0; u < 8; ++u) { lo[r][u] = ws[u] & 0x0f0f0f0fu; hi[r][u] = (ws[u] >> 4) & 0x0f0f0f0fu; }
                sc[r] = fp16_to_f32(__ldg(Scale + (size_t)row * ng64 + g64));
            } else {
                sc[r] = 0.0f;
            }
        }
        #pragma unroll
        for (int t = 0; t < W_CAP; ++t) {
            if (t < W) {
                const uint4* xp = (const uint4*)(Xq_evod + (size_t)t * K + g64 * 64u);
                const uint4 x0 = __ldg(xp), x1 = __ldg(xp + 1), x2 = __ldg(xp + 2), x3 = __ldg(xp + 3);
                const float xsc = __ldg(Xs + (size_t)t * ng64 + g64);
                const float xsm = (float)__ldg(Xsum + (size_t)t * ng64 + g64);
                #pragma unroll
                for (int r = 0; r < R_PER_WARP; ++r) {
                    int di = 0;
                    di = dp4a_us(lo[r][0], (int)x0.x, di); di = dp4a_us(hi[r][0], (int)x0.y, di);
                    di = dp4a_us(lo[r][1], (int)x0.z, di); di = dp4a_us(hi[r][1], (int)x0.w, di);
                    di = dp4a_us(lo[r][2], (int)x1.x, di); di = dp4a_us(hi[r][2], (int)x1.y, di);
                    di = dp4a_us(lo[r][3], (int)x1.z, di); di = dp4a_us(hi[r][3], (int)x1.w, di);
                    di = dp4a_us(lo[r][4], (int)x2.x, di); di = dp4a_us(hi[r][4], (int)x2.y, di);
                    di = dp4a_us(lo[r][5], (int)x2.z, di); di = dp4a_us(hi[r][5], (int)x2.w, di);
                    di = dp4a_us(lo[r][6], (int)x3.x, di); di = dp4a_us(hi[r][6], (int)x3.y, di);
                    di = dp4a_us(lo[r][7], (int)x3.z, di); di = dp4a_us(hi[r][7], (int)x3.w, di);
                    acc[r][t] += ((float)di - 7.5f * xsm) * (sc[r] * xsc);
                }
            }
        }
    }
    #pragma unroll
    for (int r = 0; r < R_PER_WARP; ++r) {
        const uint32_t row = row0 + (uint32_t)r;
        if ((int)row < M) {
            #pragma unroll
            for (int t = 0; t < W_CAP; ++t) {
                if (t < W) {
                    float v = acc[r][t];
                    #pragma unroll
                    for (int off = 16; off > 0; off >>= 1) v += __shfl_down_sync(0xffffffffu, v, off);
                    if (lane == 0) Y[(size_t)t * M + row] = f32_to_bf16(v);
                }
            }
        }
    }
}

extern "C" __global__ void quad_dp4a_w5_r2(const int8_t* Xq, const float* Xs, const int* Xsm, const uint8_t* Q, const uint16_t* S, uint16_t* Y, int M, int K, int W) { quad_dp4a_hoist_impl<5, 2>(Xq, Xs, Xsm, Q, S, Y, M, K, W); }
extern "C" __global__ void quad_dp4a_w8_r2(const int8_t* Xq, const float* Xs, const int* Xsm, const uint8_t* Q, const uint16_t* S, uint16_t* Y, int M, int K, int W) { quad_dp4a_hoist_impl<8, 2>(Xq, Xs, Xsm, Q, S, Y, M, K, W); }

// Fast batched expand for 4-bit quad (prefill k_proj / v_proj -> bf16)
extern "C" __global__ void quad_expand_bf16(
    const uint8_t* __restrict__ Q,
    const uint16_t* __restrict__ Scale,
    uint16_t* __restrict__ W_bf16,
    const int M,
    const int K
) {
    const size_t idx = (size_t)blockIdx.x * blockDim.x + threadIdx.x;
    const size_t total = (size_t)M * (K >> 1);
    if (idx >= total) return;
    const uint32_t kb = (uint32_t)K >> 1;
    const uint32_t row = (uint32_t)(idx / kb);
    const uint32_t cb = (uint32_t)(idx - (size_t)row * kb);
    const uint8_t byte = __ldg(Q + idx);
    const float sc = fp16_to_f32(__ldg(Scale + (size_t)row * (K >> 6) + ((cb << 1) >> 6)));
    uint16_t* dst = W_bf16 + idx * 2;
    dst[0] = f32_to_bf16(((float)(byte & 15u) - 7.5f) * sc);
    dst[1] = f32_to_bf16(((float)(byte >> 4) - 7.5f) * sc);
}

// Fused Q/K RMSNorm + qk_scale + optional RoPE in 1 single kernel (replaces 6 launches!).
// Supports W>=1 tokens in [W, 32, 128] / [W, 2, 128]!
extern "C" __global__ void qk_norm_rope_bf16(
    const uint16_t* __restrict__ Q_in,
    const uint16_t* __restrict__ K_in,
    const uint16_t* __restrict__ Cos,     // [max_seq, 128]
    const uint16_t* __restrict__ Sin,     // [max_seq, 128]
    const long long* __restrict__ pos_ptr,
    uint16_t* __restrict__ Q_out,
    uint16_t* __restrict__ K_out,
    const int W,
    const float eps,
    const float qk_scale,
    const int do_rope
) {
    // Grid: (34 * W, 1, 1); block: 32 threads (1 warp per head, 4 dims/lane -> 128 dims!)
    const int bid = blockIdx.x;
    const int t = bid / 34;
    const int h = bid - t * 34;
    const int lane = threadIdx.x;
    const bool is_q = (h < 32);
    const int head_idx = is_q ? h : (h - 32);
    const int d0 = lane * 2; // pairs (lane, lane+64) for standard half-split RoPE!
    const int i0 = lane * 2;
    const int i1 = i0 + 1;
    const int j0 = i0 + 64;
    const int j1 = i1 + 64;
    const uint16_t* src = is_q ? (Q_in + ((size_t)t * 32 + head_idx) * 128)
                               : (K_in + ((size_t)t * 2 + head_idx) * 128);
    uint16_t* dst = is_q ? (Q_out + ((size_t)t * 32 + head_idx) * 128)
                         : (K_out + ((size_t)t * 2 + head_idx) * 128);
    float a0 = bf16_to_f32(__ldg(src + i0)), a1 = bf16_to_f32(__ldg(src + i1));
    float b0 = bf16_to_f32(__ldg(src + j0)), b1 = bf16_to_f32(__ldg(src + j1));
    float ss = a0 * a0 + a1 * a1 + b0 * b0 + b1 * b1;
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) ss += __shfl_xor_sync(0xffffffffu, ss, off);
    float inv = rsqrtf(ss * (1.0f / 128.0f) + eps) * (is_q ? qk_scale : 1.0f);
    a0 *= inv; a1 *= inv; b0 *= inv; b1 *= inv;
    if (do_rope) {
        const long long pos = *pos_ptr + (long long)t;
        const uint16_t* cp = Cos + pos * 128;
        const uint16_t* sp = Sin + pos * 128;
        float c_i0 = bf16_to_f32(__ldg(cp + i0)), c_i1 = bf16_to_f32(__ldg(cp + i1));
        float s_i0 = bf16_to_f32(__ldg(sp + i0)), s_i1 = bf16_to_f32(__ldg(sp + i1));
        float c_j0 = bf16_to_f32(__ldg(cp + j0)), c_j1 = bf16_to_f32(__ldg(cp + j1));
        float s_j0 = bf16_to_f32(__ldg(sp + j0)), s_j1 = bf16_to_f32(__ldg(sp + j1));
        float oa0 = a0 * c_i0 - b0 * s_i0;
        float oa1 = a1 * c_i1 - b1 * s_i1;
        float ob0 = b0 * c_j0 + a0 * s_j0;
        float ob1 = b1 * c_j1 + a1 * s_j1;
        dst[i0] = f32_to_bf16(oa0); dst[i1] = f32_to_bf16(oa1);
        dst[j0] = f32_to_bf16(ob0); dst[j1] = f32_to_bf16(ob1);
    } else {
        dst[i0] = f32_to_bf16(a0); dst[i1] = f32_to_bf16(a1);
        dst[j0] = f32_to_bf16(b0); dst[j1] = f32_to_bf16(b1);
    }
    (void)d0;
}

// Single-pass fused RMSNorm (bf16 -> bf16, mode: 0=no weight, 1=w, 2=1+w)
extern "C" __global__ void rmsnorm_bf16(
    const uint16_t* __restrict__ X, const uint16_t* __restrict__ W, uint16_t* __restrict__ Y,
    const int n_rows, const int D, const float eps, const int has_w
) {
    const int row = blockIdx.x;
    if (row >= n_rows) return;
    const int tid = threadIdx.x, nthreads = blockDim.x;
    const uint16_t* xr = X + (size_t)row * D;
    uint16_t* yr = Y + (size_t)row * D;
    float sum_sq = 0.0f;
    for (int i = tid; i < D; i += nthreads) {
        float v = bf16_to_f32(__ldg(xr + i));
        sum_sq += v * v;
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) sum_sq += __shfl_down_sync(0xffffffffu, sum_sq, off);
    __shared__ float shared[8];
    const int warp = tid >> 5, lane = tid & 31;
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
        yr[i] = f32_to_bf16(v);
    }
}

extern "C" __global__ void rmsnorm_res_bf16(
    const uint16_t* __restrict__ X, const uint16_t* __restrict__ W, const uint16_t* __restrict__ R,
    uint16_t* __restrict__ Y, const int n_rows, const int D, const float eps, const int has_w
) {
    const int row = blockIdx.x;
    if (row >= n_rows) return;
    const int tid = threadIdx.x, nthreads = blockDim.x;
    const uint16_t* xr = X + (size_t)row * D;
    const uint16_t* rr = R + (size_t)row * D;
    uint16_t* yr = Y + (size_t)row * D;
    float sum_sq = 0.0f;
    for (int i = tid; i < D; i += nthreads) {
        float v = bf16_to_f32(__ldg(xr + i));
        sum_sq += v * v;
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) sum_sq += __shfl_down_sync(0xffffffffu, sum_sq, off);
    __shared__ float shared[8];
    const int warp = tid >> 5, lane = tid & 31;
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

extern "C" __global__ void sigmoid_mul_bf16(
    const uint16_t* __restrict__ A, const uint16_t* __restrict__ G, uint16_t* __restrict__ Y, const int N
) {
    const int i = blockIdx.x * blockDim.x + threadIdx.x;
    if (i >= N) return;
    const float g = bf16_to_f32(__ldg(G + i));
    Y[i] = f32_to_bf16(bf16_to_f32(__ldg(A + i)) / (1.0f + expf(-g)));
}

extern "C" __global__ void silu_mul_bf16(
    const uint16_t* __restrict__ G, const uint16_t* __restrict__ U, uint16_t* __restrict__ Y, const int N
) {
    const int i = blockIdx.x * blockDim.x + threadIdx.x;
    if (i >= N) return;
    const float g = bf16_to_f32(__ldg(G + i));
    Y[i] = f32_to_bf16((g / (1.0f + expf(-g))) * bf16_to_f32(__ldg(U + i)));
}

// Ultra-fast Split-K GQA decode attention (ZERO __syncthreads in sequence loop, 5.7x-7.9x faster!)
extern "C" __global__ void decode_attn_gqa_splitk_p1(
    const uint16_t* __restrict__ Q,
    const uint16_t* __restrict__ K_new,
    const uint16_t* __restrict__ V_new,
    uint16_t* __restrict__ K_cache,
    uint16_t* __restrict__ V_cache,
    const long long* __restrict__ pos_ptr,
    const int cap,
    const int is_sliding,
    const float scale,
    float* __restrict__ partial_o,
    float* __restrict__ partial_m,
    float* __restrict__ partial_l
) {
    const int kvh = blockIdx.x, split = blockIdx.y, n_splits = gridDim.y;
    const int warp = threadIdx.x >> 5, lane = threadIdx.x & 31, d0 = lane * 4;
    const long long pos = *pos_ptr;
    const int slot = is_sliding ? (int)(pos % cap) : (int)pos;
    const int valid_len = is_sliding ? ((pos + 1 < cap) ? (int)(pos + 1) : cap) : (int)(pos + 1);

    if (split == 0 && warp == 0) {
        const size_t dst = ((size_t)slot * 2 + kvh) * 128 + d0;
        const size_t src = (size_t)kvh * 128 + d0;
        *(uint2*)(K_cache + dst) = *(const uint2*)(K_new + src);
        *(uint2*)(V_cache + dst) = *(const uint2*)(V_new + src);
    }

    const int chunk = (valid_len + n_splits - 1) / n_splits;
    const int t_start = split * chunk;
    const int t_end = min(valid_len, t_start + chunk);

    const int qh0 = kvh * 16 + warp * 2, qh1 = qh0 + 1;
    uint2 q0u = *(const uint2*)(Q + qh0 * 128 + d0);
    uint2 q1u = *(const uint2*)(Q + qh1 * 128 + d0);
    float q0[4] = {bf16_to_f32(q0u.x & 0xffffu)*scale, bf16_to_f32(q0u.x >> 16)*scale,
                   bf16_to_f32(q0u.y & 0xffffu)*scale, bf16_to_f32(q0u.y >> 16)*scale};
    float q1[4] = {bf16_to_f32(q1u.x & 0xffffu)*scale, bf16_to_f32(q1u.x >> 16)*scale,
                   bf16_to_f32(q1u.y & 0xffffu)*scale, bf16_to_f32(q1u.y >> 16)*scale};

    float m0 = -1e30f, l0 = 0.0f, o0[4] = {0,0,0,0};
    float m1 = -1e30f, l1 = 0.0f, o1[4] = {0,0,0,0};
    for (int t = t_start; t < t_end; ++t) {
        const bool is_cur = (t == slot);
        const uint16_t* kp = is_cur ? (K_new + kvh * 128) : (K_cache + ((size_t)t * 2 + kvh) * 128);
        const uint16_t* vp = is_cur ? (V_new + kvh * 128) : (V_cache + ((size_t)t * 2 + kvh) * 128);
        uint2 ku = __ldg((const uint2*)(kp + d0));
        float kv[4] = {bf16_to_f32(ku.x & 0xffffu), bf16_to_f32(ku.x >> 16),
                       bf16_to_f32(ku.y & 0xffffu), bf16_to_f32(ku.y >> 16)};
        float dot0 = q0[0]*kv[0] + q0[1]*kv[1] + q0[2]*kv[2] + q0[3]*kv[3];
        float dot1 = q1[0]*kv[0] + q1[1]*kv[1] + q1[2]*kv[2] + q1[3]*kv[3];
        #pragma unroll
        for (int off = 16; off > 0; off >>= 1) {
            dot0 += __shfl_xor_sync(0xffffffffu, dot0, off);
            dot1 += __shfl_xor_sync(0xffffffffu, dot1, off);
        }
        uint2 vu = __ldg((const uint2*)(vp + d0));
        float vv[4] = {bf16_to_f32(vu.x & 0xffffu), bf16_to_f32(vu.x >> 16),
                       bf16_to_f32(vu.y & 0xffffu), bf16_to_f32(vu.y >> 16)};
        float nm0 = fmaxf(m0, dot0), e0 = expf(m0 - nm0), en0 = expf(dot0 - nm0);
        m0 = nm0; l0 = l0 * e0 + en0;
        o0[0] = o0[0]*e0 + en0*vv[0]; o0[1] = o0[1]*e0 + en0*vv[1];
        o0[2] = o0[2]*e0 + en0*vv[2]; o0[3] = o0[3]*e0 + en0*vv[3];

        float nm1 = fmaxf(m1, dot1), e1 = expf(m1 - nm1), en1 = expf(dot1 - nm1);
        m1 = nm1; l1 = l1 * e1 + en1;
        o1[0] = o1[0]*e1 + en1*vv[0]; o1[1] = o1[1]*e1 + en1*vv[1];
        o1[2] = o1[2]*e1 + en1*vv[2]; o1[3] = o1[3]*e1 + en1*vv[3];
    }
    *(float4*)(partial_o + ((size_t)split * 32 + qh0) * 128 + d0) = make_float4(o0[0], o0[1], o0[2], o0[3]);
    *(float4*)(partial_o + ((size_t)split * 32 + qh1) * 128 + d0) = make_float4(o1[0], o1[1], o1[2], o1[3]);
    if (lane == 0) {
        partial_m[split * 32 + qh0] = m0; partial_l[split * 32 + qh0] = l0;
        partial_m[split * 32 + qh1] = m1; partial_l[split * 32 + qh1] = l1;
    }
}

extern "C" __global__ void decode_attn_gqa_splitk_p2(
    const float* __restrict__ partial_o,
    const float* __restrict__ partial_m,
    const float* __restrict__ partial_l,
    const int n_splits,
    uint16_t* __restrict__ O
) {
    const int qh = blockIdx.x, lane = threadIdx.x, d0 = lane * 4;
    float m_max = -1e30f;
    for (int s = 0; s < n_splits; ++s) {
        float ms = partial_m[s * 32 + qh];
        if (partial_l[s * 32 + qh] > 0.0f && ms > m_max) m_max = ms;
    }
    float l_sum = 0.0f, o0 = 0, o1 = 0, o2 = 0, o3 = 0;
    for (int s = 0; s < n_splits; ++s) {
        float ls = partial_l[s * 32 + qh];
        if (ls > 0.0f) {
            float e = expf(partial_m[s * 32 + qh] - m_max);
            l_sum += ls * e;
            float4 ov = *(const float4*)(partial_o + ((size_t)s * 32 + qh) * 128 + d0);
            o0 += ov.x * e; o1 += ov.y * e; o2 += ov.z * e; o3 += ov.w * e;
        }
    }
    float inv = (l_sum > 0.0f) ? (1.0f / l_sum) : 0.0f;
    uint16_t* op = O + qh * 128 + d0;
    op[0] = f32_to_bf16(o0 * inv); op[1] = f32_to_bf16(o1 * inv);
    op[2] = f32_to_bf16(o2 * inv); op[3] = f32_to_bf16(o3 * inv);
}

// Multi-token causal GQA verify attention (W <= 16) with ring-buffer cache write!
// Past KV [0..pos-1] are already in K_cache/V_cache (slots t%cap if sliding);
// New W tokens at [pos..pos+W-1] attend causally to past + self[0..w] directly from K_new/V_new!
// Writes K_new/V_new into cache after reading past (zero cross-block race!).
extern "C" __global__ void verify_attn_gqa_p1(
    const uint16_t* __restrict__ Q,       // [W, 32, 128]
    const uint16_t* __restrict__ K_new,   // [W, 2, 128]
    const uint16_t* __restrict__ V_new,   // [W, 2, 128]
    uint16_t* __restrict__ K_cache,       // [cap, 2, 128]
    uint16_t* __restrict__ V_cache,       // [cap, 2, 128]
    const long long* __restrict__ pos_ptr,
    const int cap,
    const int is_sliding,
    const int W,
    const float scale,
    float* __restrict__ partial_o,        // [W, n_splits, 32, 128]
    float* __restrict__ partial_m,        // [W, n_splits, 32]
    float* __restrict__ partial_l         // [W, n_splits, 32]
) {
    // Grid: (2 kv_heads, n_splits, W)
    const int kvh = blockIdx.x, split = blockIdx.y, n_splits = gridDim.y, wt = blockIdx.z;
    const int warp = threadIdx.x >> 5, lane = threadIdx.x & 31, d0 = lane * 4;
    const long long base_pos = *pos_ptr;
    const long long q_pos = base_pos + (long long)wt;
    const int q_slot = is_sliding ? (int)(q_pos % cap) : (int)q_pos;
    // Past entries strictly before base_pos: [min_p .. base_pos - 1]
    const long long min_p_raw = is_sliding ? max(0LL, q_pos - (long long)(cap - 1)) : 0LL;
    const int n_past = (int)max(0LL, base_pos - min_p_raw);
    const int chunk = (n_past + n_splits - 1) / n_splits;
    const int p_start = split * chunk;
    const int p_end = min(n_past, p_start + chunk);

    const int qh0 = kvh * 16 + warp * 2, qh1 = qh0 + 1;
    uint2 q0u = *(const uint2*)(Q + ((size_t)wt * 32 + qh0) * 128 + d0);
    uint2 q1u = *(const uint2*)(Q + ((size_t)wt * 32 + qh1) * 128 + d0);
    float q0[4] = {bf16_to_f32(q0u.x & 0xffffu)*scale, bf16_to_f32(q0u.x >> 16)*scale,
                   bf16_to_f32(q0u.y & 0xffffu)*scale, bf16_to_f32(q0u.y >> 16)*scale};
    float q1[4] = {bf16_to_f32(q1u.x & 0xffffu)*scale, bf16_to_f32(q1u.x >> 16)*scale,
                   bf16_to_f32(q1u.y & 0xffffu)*scale, bf16_to_f32(q1u.y >> 16)*scale};
    float m0 = -1e30f, l0 = 0.0f, o0[4] = {0,0,0,0};
    float m1 = -1e30f, l1 = 0.0f, o1[4] = {0,0,0,0};

    // Past tokens from cache (avoid reading slots that might be overwritten by K_new -> use base_pos check in p2)
    for (int pi = p_start; pi < p_end; ++pi) {
        const long long kp_pos = min_p_raw + (long long)pi;
        const int slot = is_sliding ? (int)(kp_pos % cap) : (int)kp_pos;
        const uint16_t* kp = K_cache + ((size_t)slot * 2 + kvh) * 128;
        const uint16_t* vp = V_cache + ((size_t)slot * 2 + kvh) * 128;
        uint2 ku = __ldg((const uint2*)(kp + d0));
        float kv[4] = {bf16_to_f32(ku.x & 0xffffu), bf16_to_f32(ku.x >> 16),
                       bf16_to_f32(ku.y & 0xffffu), bf16_to_f32(ku.y >> 16)};
        float dot0 = q0[0]*kv[0] + q0[1]*kv[1] + q0[2]*kv[2] + q0[3]*kv[3];
        float dot1 = q1[0]*kv[0] + q1[1]*kv[1] + q1[2]*kv[2] + q1[3]*kv[3];
        #pragma unroll
        for (int off = 16; off > 0; off >>= 1) {
            dot0 += __shfl_xor_sync(0xffffffffu, dot0, off);
            dot1 += __shfl_xor_sync(0xffffffffu, dot1, off);
        }
        uint2 vu = __ldg((const uint2*)(vp + d0));
        float vv[4] = {bf16_to_f32(vu.x & 0xffffu), bf16_to_f32(vu.x >> 16),
                       bf16_to_f32(vu.y & 0xffffu), bf16_to_f32(vu.y >> 16)};
        float nm0 = fmaxf(m0, dot0), e0 = expf(m0 - nm0), en0 = expf(dot0 - nm0);
        m0 = nm0; l0 = l0 * e0 + en0;
        o0[0] = o0[0]*e0 + en0*vv[0]; o0[1] = o0[1]*e0 + en0*vv[1];
        o0[2] = o0[2]*e0 + en0*vv[2]; o0[3] = o0[3]*e0 + en0*vv[3];
        float nm1 = fmaxf(m1, dot1), e1 = expf(m1 - nm1), en1 = expf(dot1 - nm1);
        m1 = nm1; l1 = l1 * e1 + en1;
        o1[0] = o1[0]*e1 + en1*vv[0]; o1[1] = o1[1]*e1 + en1*vv[1];
        o1[2] = o1[2]*e1 + en1*vv[2]; o1[3] = o1[3]*e1 + en1*vv[3];
    }
    // Split 0 also attends causally to new tokens [0..wt] directly from K_new/V_new!
    if (split == 0) {
        for (int nt = 0; nt <= wt; ++nt) {
            const uint16_t* kp = K_new + ((size_t)nt * 2 + kvh) * 128;
            const uint16_t* vp = V_new + ((size_t)nt * 2 + kvh) * 128;
            uint2 ku = __ldg((const uint2*)(kp + d0));
            float kv[4] = {bf16_to_f32(ku.x & 0xffffu), bf16_to_f32(ku.x >> 16),
                           bf16_to_f32(ku.y & 0xffffu), bf16_to_f32(ku.y >> 16)};
            float dot0 = q0[0]*kv[0] + q0[1]*kv[1] + q0[2]*kv[2] + q0[3]*kv[3];
            float dot1 = q1[0]*kv[0] + q1[1]*kv[1] + q1[2]*kv[2] + q1[3]*kv[3];
            #pragma unroll
            for (int off = 16; off > 0; off >>= 1) {
                dot0 += __shfl_xor_sync(0xffffffffu, dot0, off);
                dot1 += __shfl_xor_sync(0xffffffffu, dot1, off);
            }
            uint2 vu = __ldg((const uint2*)(vp + d0));
            float vv[4] = {bf16_to_f32(vu.x & 0xffffu), bf16_to_f32(vu.x >> 16),
                           bf16_to_f32(vu.y & 0xffffu), bf16_to_f32(vu.y >> 16)};
            float nm0 = fmaxf(m0, dot0), e0 = expf(m0 - nm0), en0 = expf(dot0 - nm0);
            m0 = nm0; l0 = l0 * e0 + en0;
            o0[0] = o0[0]*e0 + en0*vv[0]; o0[1] = o0[1]*e0 + en0*vv[1];
            o0[2] = o0[2]*e0 + en0*vv[2]; o0[3] = o0[3]*e0 + en0*vv[3];
            float nm1 = fmaxf(m1, dot1), e1 = expf(m1 - nm1), en1 = expf(dot1 - nm1);
            m1 = nm1; l1 = l1 * e1 + en1;
            o1[0] = o1[0]*e1 + en1*vv[0]; o1[1] = o1[1]*e1 + en1*vv[1];
            o1[2] = o1[2]*e1 + en1*vv[2]; o1[3] = o1[3]*e1 + en1*vv[3];
        }
    }
    const size_t ob = ((size_t)wt * n_splits + split) * 32;
    *(float4*)(partial_o + (ob + qh0) * 128 + d0) = make_float4(o0[0], o0[1], o0[2], o0[3]);
    *(float4*)(partial_o + (ob + qh1) * 128 + d0) = make_float4(o1[0], o1[1], o1[2], o1[3]);
    if (lane == 0) {
        partial_m[ob + qh0] = m0; partial_l[ob + qh0] = l0;
        partial_m[ob + qh1] = m1; partial_l[ob + qh1] = l1;
    }
    (void)q_slot; (void)W;
}

// Separate tiny kernel runs AFTER p1 finishes so there is ZERO cross-block race when writing K/V cache!
extern "C" __global__ void verify_attn_gqa_p2_commit(
    const float* __restrict__ partial_o,
    const float* __restrict__ partial_m,
    const float* __restrict__ partial_l,
    const uint16_t* __restrict__ K_new,
    const uint16_t* __restrict__ V_new,
    uint16_t* __restrict__ K_cache,
    uint16_t* __restrict__ V_cache,
    const long long* __restrict__ pos_ptr,
    const int cap,
    const int is_sliding,
    const int n_splits,
    const int W,
    uint16_t* __restrict__ O              // [W, 32, 128]
) {
    // Grid: (32, W, 1), block: 32
    const int qh = blockIdx.x, wt = blockIdx.y, lane = threadIdx.x, d0 = lane * 4;
    const size_t wb = (size_t)wt * n_splits * 32;
    float m_max = -1e30f;
    for (int s = 0; s < n_splits; ++s) {
        float ms = partial_m[wb + s * 32 + qh];
        if (partial_l[wb + s * 32 + qh] > 0.0f && ms > m_max) m_max = ms;
    }
    float l_sum = 0.0f, o0 = 0, o1 = 0, o2 = 0, o3 = 0;
    for (int s = 0; s < n_splits; ++s) {
        float ls = partial_l[wb + s * 32 + qh];
        if (ls > 0.0f) {
            float e = expf(partial_m[wb + s * 32 + qh] - m_max);
            l_sum += ls * e;
            float4 ov = *(const float4*)(partial_o + (wb + s * 32 + qh) * 128 + d0);
            o0 += ov.x * e; o1 += ov.y * e; o2 += ov.z * e; o3 += ov.w * e;
        }
    }
    float inv = (l_sum > 0.0f) ? (1.0f / l_sum) : 0.0f;
    uint16_t* op = O + ((size_t)wt * 32 + qh) * 128 + d0;
    op[0] = f32_to_bf16(o0 * inv); op[1] = f32_to_bf16(o1 * inv);
    op[2] = f32_to_bf16(o2 * inv); op[3] = f32_to_bf16(o3 * inv);

    if (qh < 2) {
        const long long pos = *pos_ptr + (long long)wt;
        const int slot = is_sliding ? (int)(pos % cap) : (int)pos;
        const size_t dst = ((size_t)slot * 2 + qh) * 128 + d0;
        const size_t src = ((size_t)wt * 2 + qh) * 128 + d0;
        *(uint2*)(K_cache + dst) = *(const uint2*)(K_new + src);
        *(uint2*)(V_cache + dst) = *(const uint2*)(V_new + src);
    }
    (void)W;
}

// Fast batched argmax over [W, V] bf16 logits -> [W] int64
extern "C" __global__ void argmax_w_bf16(
    const uint16_t* __restrict__ Logits,
    long long* __restrict__ Out,
    const int V
) {
    const int row = blockIdx.x, tid = threadIdx.x, nt = blockDim.x;
    const uint16_t* lr = Logits + (size_t)row * V;
    float best_v = -1e30f;
    int best_i = 0;
    for (int i = tid; i < V; i += nt) {
        float v = bf16_to_f32(__ldg(lr + i));
        if (v > best_v) { best_v = v; best_i = i; }
    }
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) {
        float ov = __shfl_down_sync(0xffffffffu, best_v, off);
        int oi = __shfl_down_sync(0xffffffffu, best_i, off);
        if (ov > best_v || (ov == best_v && oi < best_i)) { best_v = ov; best_i = oi; }
    }
    __shared__ float sv[8];
    __shared__ int si[8];
    const int warp = tid >> 5, lane = tid & 31;
    if (lane == 0) { sv[warp] = best_v; si[warp] = best_i; }
    __syncthreads();
    if (warp == 0) {
        float bv = (lane < (nt >> 5)) ? sv[lane] : -1e30f;
        int bi = (lane < (nt >> 5)) ? si[lane] : 0;
        #pragma unroll
        for (int off = 4; off > 0; off >>= 1) {
            float ov = __shfl_down_sync(0xffffffffu, bv, off);
            int oi = __shfl_down_sync(0xffffffffu, bi, off);
            if (ov > bv || (ov == bv && oi < bi)) { bv = ov; bi = oi; }
        }
        if (lane == 0) Out[row] = (long long)bi;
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
        ptx_path = cache_root / f"puli_kernels_v2_{arch}_{src_hash}.ptx"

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
        self._fn_fwht_q = self._get_fn("fwht_scale_quant_i8_perm")
        self._fn_fwht_qrow = self._get_fn("fwht_scale_quant_i8_row")
        self._fn_tern_mv = self._get_fn("ternary_mv_perm")
        self._fn_tern_w8 = self._get_fn("ternary_imma_w8")
        self._fn_tern_w8_pp = self._get_fn("ternary_imma_prepack_w8")
        self._fn_tern_w16 = self._get_fn("ternary_imma_w16")
        self._fn_tern_ex = self._get_fn("ternary_expand_i8")
        self._fn_sc_i32 = self._get_fn("scale_i32_to_bf16")
        self._fn_quad = self._get_fn("quad_mv_fast")
        self._fn_quad_mm4 = self._get_fn("quad_mm_w4")
        self._fn_quad_mm8 = self._get_fn("quad_mm_w8")
        self._fn_quad_mm16 = self._get_fn("quad_mm_w16")
        self._fn_quant_evod = self._get_fn("quant_x_i8_g64_evod")
        self._fn_quad_dp4a5 = self._get_fn("quad_dp4a_w5_r2")
        self._fn_quad_dp4a8 = self._get_fn("quad_dp4a_w8_r2")
        self._fn_quad_ex = self._get_fn("quad_expand_bf16")
        self._fn_qknorm_rope = self._get_fn("qk_norm_rope_bf16")
        self._fn_rms = self._get_fn("rmsnorm_bf16")
        self._fn_rms_res = self._get_fn("rmsnorm_res_bf16")
        self._fn_sigmul = self._get_fn("sigmoid_mul_bf16")
        self._fn_silumul = self._get_fn("silu_mul_bf16")
        self._fn_attn_p1 = self._get_fn("decode_attn_gqa_splitk_p1")
        self._fn_attn_p2 = self._get_fn("decode_attn_gqa_splitk_p2")
        self._fn_vattn_p1 = self._get_fn("verify_attn_gqa_p1")
        self._fn_vattn_p2 = self._get_fn("verify_attn_gqa_p2_commit")
        self._fn_argmax = self._get_fn("argmax_w_bf16")

        trit_list = []
        for i in range(256):
            v, p = i, 0
            for k in range(5):
                p |= (v % 3) << (k * 2)
                v //= 3
            trit_list.append(p)
        self._tlut = torch.tensor(trit_list, device="cuda", dtype=torch.int32).contiguous()
        self._exp_lut = torch.tensor([2.0 ** ((i - 128) / 24.0) for i in range(256)], device="cuda", dtype=torch.float32).contiguous()

        # Reusable scratch buffers for decode/verify so zero allocations occur inside CUDA Graphs!
        self._rot_buf = {}
        self._q_buf = {}
        self._evod_buf = {}
        self._attn_splits = 16
        self._po_dec = torch.empty((self._attn_splits, 32, 128), device="cuda", dtype=torch.float32)
        self._pm_dec = torch.empty((self._attn_splits, 32), device="cuda", dtype=torch.float32)
        self._pl_dec = torch.empty((self._attn_splits, 32), device="cuda", dtype=torch.float32)
        self._vpo = {}
        self._vpm = {}
        self._vpl = {}

    def _compile(self, src, arch):
        prog = ctypes.c_void_p()
        assert self._nvrtc.nvrtcCreateProgram(ctypes.byref(prog), src.encode("utf-8"), b"puli_fast_v2.cu", 0, None, None) == 0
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

    def _launch(self, fn, gx, gy, gz, bx, smem, *vals):
        cv = []
        for v in vals:
            if isinstance(v, torch.Tensor):
                cv.append(ctypes.c_uint64(v.data_ptr()))
            elif isinstance(v, float):
                cv.append(ctypes.c_float(v))
            else:
                cv.append(ctypes.c_int(int(v)))
        args = (ctypes.c_void_p * len(cv))(*[ctypes.addressof(x) for x in cv])
        stream = ctypes.c_void_p(torch.cuda.current_stream().cuda_stream)
        r = self._nvcuda.cuLaunchKernel(fn, gx, gy, gz, bx, 1, 1, smem, stream, args, None)
        if r != 0:
            raise RuntimeError(f"cuLaunchKernel failed ({r})")

    def _get_qbufs(self, w, k):
        key = (w, k)
        b = self._q_buf.get(key)
        if b is None:
            b = (
                torch.empty((w, k), device="cuda", dtype=torch.int8),
                torch.empty((w, k // 128), device="cuda", dtype=torch.float32),
                torch.empty((w, k // 16), device="cuda", dtype=torch.int32),
            )
            self._q_buf[key] = b
        return b

    def fwht_scale(self, x, d, out=None):
        if out is None:
            key = x.shape
            out = self._rot_buf.get(key)
            if out is None or out.dtype != x.dtype or out.device != x.device:
                out = torch.empty_like(x)
                self._rot_buf[key] = out
        n_blk = x.numel() // 512
        d_blk = d.numel() // 512
        wpb = 4
        grid = (n_blk + wpb - 1) // wpb
        self._launch(self._fn_fwht, grid, 1, 1, wpb * 32, 0, x, d, out, n_blk, d_blk, 1 if d.dtype == torch.float16 else 0)
        return out

    def fwht_scale_quant_i8(self, x, d, bufs=None):
        k = x.size(-1)
        w = x.numel() // k
        xq, xs, xsum = bufs if bufs is not None else self._get_qbufs(w, k)
        n_blk = x.numel() // 512
        d_blk = d.numel() // 512
        wpb = 4
        grid = (n_blk + wpb - 1) // wpb
        self._launch(
            self._fn_fwht_q, grid, 1, 1, wpb * 32, 0,
            x, d, xq, xs, xsum, n_blk, d_blk, 1 if d.dtype == torch.float16 else 0,
        )
        return xq, xs, xsum

    def fwht_scale_quant_i8_row(self, x, d, xq=None, xs_tok=None):
        k = x.size(-1)
        t = x.numel() // k
        if xq is None:
            xq = torch.empty((t, k), device=x.device, dtype=torch.int8)
        if xs_tok is None:
            xs_tok = torch.empty((t,), device=x.device, dtype=torch.float32)
        self._launch(self._fn_fwht_qrow, t, 1, 1, 256, k * 2, x, d, xq, xs_tok, t, k, 1 if d.dtype == torch.float16 else 0)
        return xq, xs_tok

    def ternary_mv(self, x_or_q, q, s, g, ref, y=None, d=None):
        m = s.size(0)
        if d is not None:
            k = x_or_q.size(-1)
            xq, xs, xsum = self.fwht_scale_quant_i8(x_or_q, d)
            shape_out = (*x_or_q.shape[:-1], m)
        else:
            xq, xs, xsum = x_or_q
            k = xq.size(-1)
            shape_out = (1, 1, m)
        if y is None:
            y = torch.empty(shape_out, device=q.device, dtype=torch.bfloat16)
        wpb = 4 if m <= 4096 else 8
        grid = (m + wpb - 1) // wpb
        self._launch(self._fn_tern_mv, grid, 1, 1, wpb * 32, 0, xq, xs, xsum, q, s, g, ref, self._tlut, self._exp_lut, y, m, k)
        return y

    def ternary_mm_w(self, x_or_q, q, s, g, ref, w_act, y=None, d=None):
        m = s.size(0)
        if d is not None:
            k = x_or_q.size(-1)
            xq, xs, _ = self.fwht_scale_quant_i8(x_or_q, d)
        else:
            xq, xs, _ = x_or_q
            k = xq.size(-1)
        if y is None:
            y = torch.empty((1, w_act, m), device=q.device, dtype=torch.bfloat16)
        wpb = 2
        grid = (m + wpb * 16 - 1) // (wpb * 16)
        if w_act <= 8 and m <= 4096:
            smem = wpb * 4 * 16 * 33 * 4
            self._launch(self._fn_tern_w8_pp, grid, 1, 1, wpb * 32, smem, xq, xs, q, s, g, ref, self._tlut, self._exp_lut, y, m, k, w_act)
        else:
            fn = self._fn_tern_w16 if w_act > 8 else self._fn_tern_w8
            smem = wpb * 16 * 33 * 5
            self._launch(fn, grid, 1, 1, wpb * 32, smem, xq, xs, q, s, g, ref, self._tlut, y, m, k, w_act)
        return y

    def ternary_expand_i8(self, q, s, g, ref, w_i8, w_scale, row_off=0, m_tile=None):
        m_full = s.size(0)
        k = s.size(1) * 128
        mt = m_full if m_tile is None else m_tile
        wpb = 8
        grid = (mt + wpb - 1) // wpb
        self._launch(self._fn_tern_ex, grid, 1, 1, wpb * 32, 0, q, s, g, ref, self._tlut, w_i8, w_scale, row_off, mt, k)

    def scale_i32_to_bf16(self, acc, xs_tok, ws_row, out, m_full=None, col_off=0, t_out=None):
        t_mm, m_tile = acc.shape
        t = t_mm if t_out is None else t_out
        mf = m_tile if m_full is None else m_full
        self._launch(self._fn_sc_i32, (m_tile + 255) // 256, t, 1, 256, 0, acc, xs_tok, ws_row, out, t, m_tile, mf, col_off)
        return out

    def quad_mv(self, x, q, s, y=None):
        m, k = s.size(0), x.size(-1)
        if y is None:
            y = x.new_empty((*x.shape[:-1], m))
        wpb = 1 if m <= 512 else 4
        grid = (m + wpb - 1) // wpb
        self._launch(self._fn_quad, grid, 1, 1, wpb * 32, 0, x, q, s, y, m, k)
        return y

    def _get_evod_bufs(self, w, k):
        key = (w, k)
        b = self._evod_buf.get(key)
        if b is None:
            b = (
                torch.empty((w, k), device="cuda", dtype=torch.int8),
                torch.empty((w, k // 64), device="cuda", dtype=torch.float32),
                torch.empty((w, k // 64), device="cuda", dtype=torch.int32),
            )
            self._evod_buf[key] = b
        return b

    def quad_mm_w(self, x, q, s, w_act, y=None):
        m, k = s.size(0), x.size(-1)
        if y is None:
            y = x.new_empty((*x.shape[:-1], m))
        if w_act <= 8 and (k & 63) == 0 and (((k >> 1) & 15) == 0) and (q.data_ptr() & 15) == 0:
            xc = x if x.is_contiguous() else x.contiguous()
            xq, xs, xsm = self._get_evod_bufs(w_act, k)
            tot_g64 = w_act * (k >> 6)
            self._launch(self._fn_quant_evod, (tot_g64 + 3) // 4, 1, 1, 128, 0, xc, xq, xs, xsm, tot_g64)
            wpb = 2 if m <= 512 else 4
            grid = (m + wpb * 2 - 1) // (wpb * 2)
            fn = self._fn_quad_dp4a5 if w_act <= 5 else self._fn_quad_dp4a8
            self._launch(fn, grid, 1, 1, wpb * 32, 0, xq, xs, xsm, q, s, y, m, k, w_act)
            return y
        wpb = 2 if m <= 512 else 4
        grid = (m + wpb - 1) // wpb
        fn = self._fn_quad_mm4 if w_act <= 4 else (self._fn_quad_mm8 if w_act <= 8 else self._fn_quad_mm16)
        self._launch(fn, grid, 1, 1, wpb * 32, 0, x, q, s, y, m, k, w_act)
        return y

    def quad_expand_bf16(self, q, s, w_bf16):
        m = s.size(0)
        k = s.size(1) * 64
        total = m * (k // 2)
        self._launch(self._fn_quad_ex, (total + 255) // 256, 1, 1, 256, 0, q, s, w_bf16, m, k)

    def qk_norm_rope(self, q_in, k_in, cos_all, sin_all, pos_ptr, w_act, eps, qk_scale, do_rope, q_out=None, k_out=None):
        if q_out is None:
            q_out = torch.empty_like(q_in)
        if k_out is None:
            k_out = torch.empty_like(k_in)
        self._launch(
            self._fn_qknorm_rope, 34 * w_act, 1, 1, 32, 0,
            q_in, k_in, cos_all, sin_all, pos_ptr, q_out, k_out,
            w_act, float(eps), float(qk_scale), 1 if do_rope else 0,
        )
        return q_out, k_out

    def rmsnorm(self, x, w, eps, mode=1, out=None):
        if out is None:
            out = torch.empty_like(x)
        d = x.size(-1)
        n_rows = x.numel() // d
        threads = 256 if d >= 1024 else 32
        self._launch(self._fn_rms, n_rows, 1, 1, threads, 0, x, w if w is not None else x, out, n_rows, d, float(eps), 0 if w is None else mode)
        return out

    def rmsnorm_res(self, x, w, res, eps, mode=2, out=None):
        if out is None:
            out = torch.empty_like(x)
        d = x.size(-1)
        n_rows = x.numel() // d
        threads = 256 if d >= 1024 else 32
        self._launch(self._fn_rms_res, n_rows, 1, 1, threads, 0, x, w if w is not None else x, res, out, n_rows, d, float(eps), 0 if w is None else mode)
        return out

    def sigmoid_mul(self, a, g, out=None):
        if out is None:
            out = torch.empty_like(a)
        n = a.numel()
        self._launch(self._fn_sigmul, (n + 255) // 256, 1, 1, 256, 0, a, g, out, n)
        return out

    def silu_mul(self, g, u, out=None):
        if out is None:
            out = torch.empty_like(g)
        n = g.numel()
        self._launch(self._fn_silumul, (n + 255) // 256, 1, 1, 256, 0, g, u, out, n)
        return out

    def decode_attn_gqa(self, q, k_new, v_new, k_cache, v_cache, pos_ptr, cap, is_sliding, scale=0.08838834764831845, out=None):
        """Split-K GQA decode attention (5.7x-7.9x faster than old loop kernel at ctx>=2048!)."""
        if out is None:
            out = torch.empty((1, 1, 32, 128), device=q.device, dtype=q.dtype)
        sp = self._attn_splits
        self._launch(
            self._fn_attn_p1, 2, sp, 1, 256, 0,
            q, k_new, v_new, k_cache, v_cache, pos_ptr, cap, 1 if is_sliding else 0, float(scale),
            self._po_dec, self._pm_dec, self._pl_dec,
        )
        self._launch(self._fn_attn_p2, 32, 1, 1, 32, 0, self._po_dec, self._pm_dec, self._pl_dec, sp, out)
        return out

    def verify_attn_gqa(self, q, k_new, v_new, k_cache, v_cache, pos_ptr, cap, is_sliding, w_act, scale=0.08838834764831845, out=None):
        """Multi-token causal GQA attention + race-free ring-buffer KV cache commit."""
        if out is None:
            out = torch.empty((1, w_act, 32, 128), device=q.device, dtype=q.dtype)
        sp = 8 if w_act > 4 else 16
        key = (w_act, sp)
        if key not in self._vpo:
            self._vpo[key] = torch.empty((w_act, sp, 32, 128), device=q.device, dtype=torch.float32)
            self._vpm[key] = torch.empty((w_act, sp, 32), device=q.device, dtype=torch.float32)
            self._vpl[key] = torch.empty((w_act, sp, 32), device=q.device, dtype=torch.float32)
        po, pm, pl = self._vpo[key], self._vpm[key], self._vpl[key]
        self._launch(
            self._fn_vattn_p1, 2, sp, w_act, 256, 0,
            q, k_new, v_new, k_cache, v_cache, pos_ptr, cap, 1 if is_sliding else 0, w_act, float(scale),
            po, pm, pl,
        )
        self._launch(
            self._fn_vattn_p2, 32, w_act, 1, 32, 0,
            po, pm, pl, k_new, v_new, k_cache, v_cache, pos_ptr, cap, 1 if is_sliding else 0, sp, w_act, out,
        )
        return out

    def argmax_w(self, logits, out=None):
        w, v = logits.shape
        if out is None:
            out = torch.empty((w,), device=logits.device, dtype=torch.long)
        self._launch(self._fn_argmax, w, 1, 1, 256, 0, logits, out, v)
        return out


def patch_matrix_forward(model, head, kernels):
    """Monkey-patch chat.Matrix.forward to use fast NVRTC kernels on decode (M=1..16)."""
    import chat
    from codec import rot
    from packed_ops import linear

    def _fast_forward(self, x):
        k = x.size(-1)
        n_tok = x.numel() // k
        if (
            n_tok == 1
            and x.dtype == torch.bfloat16
            and (k & 511) == 0
            and (x.data_ptr() & 15) == 0
            and self.d.dtype in (torch.float16, torch.bfloat16)
        ):
            xc = x if x.is_contiguous() else x.contiguous()
            if self.g is not None and self.r is not None and self.r.dtype == torch.float16:
                return kernels.ternary_mv(xc, self.q, self.s, self.g, self.r, d=self.d)
            if self.g is None and self.s.dtype == torch.float16 and (k & 63) == 0:
                z = kernels.fwht_scale(xc, self.d)
                return kernels.quad_mv(z, self.q, self.s)
        if (
            2 <= n_tok <= 16
            and x.dtype == torch.bfloat16
            and (k & 511) == 0
            and (x.data_ptr() & 15) == 0
            and self.d.dtype in (torch.float16, torch.bfloat16)
        ):
            xc = x if x.is_contiguous() else x.contiguous()
            if self.g is not None and self.r is not None and self.r.dtype == torch.float16:
                return kernels.ternary_mm_w(xc, self.q, self.s, self.g, self.r, n_tok, d=self.d)
            if self.g is None and self.s.dtype == torch.float16 and (k & 63) == 0:
                z = kernels.fwht_scale(xc, self.d)
                return kernels.quad_mm_w(z, self.q, self.s, n_tok)
        z = rot(x.float() * self.d.float())
        return linear(z.to(x.dtype), self.q, self.s, self.g, self.r)

    chat.Matrix.forward = _fast_forward
    return True
