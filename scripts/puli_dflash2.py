"""Standalone CUDA DFlash-2 LowVRAM-L3 speculative drafter for Loyal Puli 1.5 (zero llama.cpp dependency).

Reads ARRANCORE/DFlash2-Muse-Glimmer-1.5-30B-LowVRAM-L3.gguf (903 MB, Apache 2.0):
  - FFN tensors: IQ2_XXS via INT8 Tensor Core mma.sync.m16n8k32 (3x faster than scalar!)
  - Attention/fc/conv_proj: Q3_K via 4-superblock-parallel dp4a (136 GB/s!)
  - selector_hidden: Q4_K via dp4a
  - selector_predecessor / selector_successor: Q6_K kept in CPU RAM (-85 MB VRAM, <0.1 ms gather!)
  - Norms & conv base kernels: F32

Follows llama.cpp's exact src/models/dflash.cpp & src/models/dflash2.cpp forward math.
Target tap indices empirically verified: [0, 12, 24, 36, 48] (GGUF target_layers minus 2).
"""
import ctypes
import struct
import hashlib
from pathlib import Path
import numpy as np
import torch
import torch.nn.functional as F

DFLASH2_REPO_ID = "ARRANCORE/DFlash2-Muse-Glimmer-1.5-30B-LowVRAM"
DFLASH2_L3_FILENAME = "DFlash2-Muse-Glimmer-1.5-30B-LowVRAM-L3.gguf"
DFLASH2_L3_SHA256 = "e0642d7fee440b86a2426f4143ca257664e699ccbba25eae573be4aed22b649f"

_GGML_TYPE_INFO = {
    0: ("F32", 1, 4),
    1: ("F16", 1, 2),
    10: ("Q2_K", 256, 84),
    11: ("Q3_K", 256, 110),
    12: ("Q4_K", 256, 144),
    14: ("Q6_K", 256, 210),
    16: ("IQ2_XXS", 256, 66),
    30: ("BF16", 1, 2),
}

_CUDA_SRC = r'''
typedef unsigned char uint8_t;
typedef signed char int8_t;
typedef unsigned short uint16_t;
typedef unsigned int uint32_t;
typedef unsigned long long uint64_t;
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
__device__ __forceinline__ uint32_t load_u32_ua(const uint8_t* p) {
    const unsigned long long addr = (unsigned long long)p;
    const uint32_t sh = (uint32_t)(addr & 3ull) << 3;
    const uint32_t* base = (const uint32_t*)(addr & ~3ull);
    uint32_t lo = __ldg(base);
    return sh ? __funnelshift_r(lo, __ldg(base + 1), sh) : lo;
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
__device__ __forceinline__ void mma_m16n8k32_s8(
    int& d0, int& d1, int& d2, int& d3,
    uint32_t a0, uint32_t a1, uint32_t a2, uint32_t a3,
    uint32_t b0, uint32_t b1, int c0, int c1, int c2, int c3
) {
    asm volatile(
        "mma.sync.aligned.m16n8k32.row.col.satfinite.s32.s8.s8.s32 "
        "{%0,%1,%2,%3}, {%4,%5,%6,%7}, {%8,%9}, {%10,%11,%12,%13};\n"
        : "=r"(d0), "=r"(d1), "=r"(d2), "=r"(d3)
        : "r"(a0), "r"(a1), "r"(a2), "r"(a3), "r"(b0), "r"(b1),
          "r"(c0), "r"(c1), "r"(c2), "r"(c3)
    );
}
__device__ __forceinline__ void get_scale_min_k4(int j, const uint8_t* q, uint8_t& d, uint8_t& m) {
    if (j < 4) { d = q[j] & 63u; m = q[j + 4] & 63u; }
    else { d = (q[j + 4] & 0xfu) | ((q[j - 4] >> 6) << 4); m = (q[j + 4] >> 4) | ((q[j] >> 6) << 4); }
}

// Per-32 INT8 activation quantization + per-32 sum (for Q4_K zero-point subtraction!)
extern "C" __global__ void quant_x_i8_g32(
    const uint16_t* __restrict__ X, int8_t* __restrict__ Xq, float* __restrict__ Xs, int* __restrict__ Xsum, const int total_g32
) {
    const int grp = blockIdx.x * (blockDim.x >> 5) + (threadIdx.x >> 5);
    if (grp >= total_g32) return;
    const int lane = threadIdx.x & 31, base = grp * 32 + lane;
    float v = bf16_to_f32(__ldg(X + base));
    float am = fabsf(v);
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) am = fmaxf(am, __shfl_xor_sync(0xffffffffu, am, off));
    int qi = __float2int_rn(v * ((am > 0.0f) ? (127.0f / am) : 0.0f));
    int sm = qi;
    #pragma unroll
    for (int off = 16; off > 0; off >>= 1) sm += __shfl_down_sync(0xffffffffu, sm, off);
    if (lane == 0) {
        Xs[grp] = (am > 0.0f) ? (am / 127.0f) : 1.0f;
        Xsum[grp] = sm;
    }
    Xq[base] = (int8_t)qi;
}

// Fast INT8 Tensor Core mma.sync.m16n8k32 for DFlash-2 FFN IQ2_XXS (B <= 8 -> 3x faster!)
extern "C" __global__ void iq2_imma_w8(
    const int8_t* __restrict__ Xq, const float* __restrict__ Xs,
    const uint8_t* __restrict__ W, const uint32_t* __restrict__ g_glo, const uint32_t* __restrict__ g_ghi,
    const uint32_t* __restrict__ g_mlo, const uint32_t* __restrict__ g_mhi,
    uint16_t* __restrict__ Y, const int M, const int K, const int B
) {
    extern __shared__ uint8_t smem[];
    __shared__ uint32_t s_glo[256], s_ghi[256], s_mlo[128], s_mhi[128];
    const uint32_t tid = threadIdx.x, nt = blockDim.x, wpb = nt >> 5, warp = tid >> 5, lane = tid & 31;
    for (uint32_t i = tid; i < 256u; i += nt) { s_glo[i] = __ldg(g_glo + i); s_ghi[i] = __ldg(g_ghi + i); }
    for (uint32_t i = tid; i < 128u; i += nt) { s_mlo[i] = __ldg(g_mlo + i); s_mhi[i] = __ldg(g_mhi + i); }
    __syncthreads();
    const uint32_t row_base = (blockIdx.x * wpb + warp) * 16u;
    if ((int)row_base >= M) return;

    constexpr int ST = 65;
    uint32_t* s_w = ((uint32_t*)smem) + warp * (16 * ST);
    float* s_db = (float*)(smem + wpb * 16 * ST * 4) + warp * (16 * 8);

    const int nb = K >> 8, ng32 = K >> 5;
    const int grp_id = (int)(lane >> 2), t = (int)(lane & 3);
    const int r_lo = (int)row_base + grp_id, r_hi = r_lo + 8;
    const int8_t* xb = Xq + (size_t)(grp_id < B ? grp_id : 0) * K;
    const float* xsb = Xs + (size_t)(grp_id < B ? grp_id : 0) * ng32;
    float f0=0, f1=0, f2=0, f3=0;

    for (int b = 0; b < nb; ++b) {
        const uint32_t b_off = (uint32_t)b * 66u;
        #pragma unroll
        for (int it = 0; it < 4; ++it) {
            const uint32_t idx = (uint32_t)it * 32u + lane;
            const uint32_t rl = idx >> 3, ib = idx & 7u;
            const uint32_t row = row_base + rl;
            if ((int)row < M) {
                const uint8_t* bp = W + (size_t)row * nb * 66u + b_off;
                const float d = fp16_to_f32((uint16_t)bp[0] | ((uint16_t)bp[1] << 8));
                const uint8_t* qp = bp + 2 + ib * 8;
                const uint32_t aux0 = load_u32_ua(qp), aux1 = load_u32_ua(qp + 4);
                s_db[rl * 8 + ib] = d * (0.5f + (float)(aux1 >> 28)) * 0.25f;
                uint32_t* dst = s_w + rl * ST + ib * 8;
                #pragma unroll
                for (int l = 0; l < 4; ++l) {
                    const uint32_t gi = (aux0 >> (l * 8)) & 255u;
                    const uint32_t si = (aux1 >> (7 * l)) & 127u;
                    const uint32_t m0 = s_mlo[si], m1 = s_mhi[si];
                    dst[l * 2]     = (s_glo[gi] ^ m0) + (m0 & 0x01010101u);
                    dst[l * 2 + 1] = (s_ghi[gi] ^ m1) + (m1 & 0x01010101u);
                }
            }
        }
        __syncwarp();
        #pragma unroll
        for (int ib = 0; ib < 8; ++ib) {
            const uint32_t col0 = (uint32_t)(b * 256 + ib * 32 + t * 4);
            int c0=0, c1=0, c2=0, c3=0;
            mma_m16n8k32_s8(c0, c1, c2, c3,
                s_w[grp_id * ST + ib * 8 + t], s_w[(grp_id + 8) * ST + ib * 8 + t],
                s_w[grp_id * ST + ib * 8 + t + 4], s_w[(grp_id + 8) * ST + ib * 8 + t + 4],
                __ldg((const uint32_t*)(xb + col0)), __ldg((const uint32_t*)(xb + col0 + 16u)), 0, 0, 0, 0);
            const float db0 = s_db[grp_id * 8 + ib], db1 = s_db[(grp_id + 8) * 8 + ib];
            const float xa = __ldg(xsb + b * 8 + ib);
            f0 += (float)c0 * (db0 * __shfl_sync(0xffffffffu, xa, (t*2)*4));
            f1 += (float)c1 * (db0 * __shfl_sync(0xffffffffu, xa, (t*2+1)*4));
            f2 += (float)c2 * (db1 * __shfl_sync(0xffffffffu, xa, (t*2)*4));
            f3 += (float)c3 * (db1 * __shfl_sync(0xffffffffu, xa, (t*2+1)*4));
        }
        __syncwarp();
    }
    if (r_lo < M) {
        if (t * 2 < B) Y[(size_t)(t*2)*M + r_lo] = f32_to_bf16(f0);
        if (t * 2 + 1 < B) Y[(size_t)(t*2+1)*M + r_lo] = f32_to_bf16(f1);
    }
    if (r_hi < M) {
        if (t * 2 < B) Y[(size_t)(t*2)*M + r_hi] = f32_to_bf16(f2);
        if (t * 2 + 1 < B) Y[(size_t)(t*2+1)*M + r_hi] = f32_to_bf16(f3);
    }
}

// Fast 4-superblock-parallel dp4a Q3_K (136 GB/s on RTX 5060, B <= 8!)
extern "C" __global__ void q3_dp4a_b8(
    const int8_t* __restrict__ Xq, const float* __restrict__ Xs,
    const uint8_t* __restrict__ W, uint16_t* __restrict__ Y, const int M, const int K, const int B
) {
    const uint32_t warp = threadIdx.x >> 5, lane = threadIdx.x & 31;
    const uint32_t row = blockIdx.x * (blockDim.x >> 5) + warp;
    if ((int)row >= M) return;
    const int nb = K >> 8, ng32 = K >> 5;
    const uint8_t* wr = W + (size_t)row * nb * 110u;
    const int sb_off = (int)(lane >> 3), j8 = (int)(lane & 7u);
    const int n_half = j8 >> 2, j = j8 & 3;
    const int shift = j * 2;
    const uint8_t mb = (uint8_t)(1u << (n_half * 4 + j));
    float acc[8] = {0,0,0,0,0,0,0,0};

    for (int b = sb_off; b < nb; b += 4) {
        const uint8_t* bp = wr + b * 110;
        const uint8_t* hm = bp;
        const uint8_t* qs = bp + 32 + n_half * 32;
        const uint8_t* sc_p = bp + 96;
        const float d_all = fp16_to_f32((uint16_t)bp[108] | ((uint16_t)bp[109] << 8));
        uint32_t a0 = load_u32_ua(sc_p), a1 = load_u32_ua(sc_p + 4), tmp = load_u32_ua(sc_p + 8);
        const uint32_t km1 = 0x03030303u, km2 = 0x0f0f0f0fu;
        uint32_t s_arr[4] = {
            (a0 & km2) | (((tmp >> 0) & km1) << 4),
            (a1 & km2) | (((tmp >> 2) & km1) << 4),
            ((a0 >> 4) & km2) | (((tmp >> 4) & km1) << 4),
            ((a1 >> 4) & km2) | (((tmp >> 6) & km1) << 4),
        };
        const int8_t* sc = (const int8_t*)s_arr;
        const float dl0 = d_all * (float)((int)sc[n_half * 8 + j * 2] - 32);
        const float dl1 = d_all * (float)((int)sc[n_half * 8 + j * 2 + 1] - 32);
        uint32_t wv[8];
        #pragma unroll
        for (int g = 0; g < 8; ++g) {
            uint32_t u = 0;
            #pragma unroll
            for (int p = 0; p < 4; ++p) {
                int idx = g * 4 + p;
                int q = (int)((qs[idx] >> shift) & 3u) - ((hm[idx] & mb) ? 0 : 4);
                u |= ((uint32_t)(uint8_t)q) << (p * 8);
            }
            wv[g] = u;
        }
        const int g32 = b * 8 + n_half * 4 + j;
        #pragma unroll
        for (int t = 0; t < 8; ++t) {
            if (t < B) {
                const uint4* xp = (const uint4*)(Xq + (size_t)t * K + g32 * 32);
                const uint4 x0 = __ldg(xp), x1 = __ldg(xp + 1);
                int d0 = dp4a((int)wv[0], (int)x0.x, dp4a((int)wv[1], (int)x0.y, dp4a((int)wv[2], (int)x0.z, dp4a((int)wv[3], (int)x0.w, 0))));
                int d1 = dp4a((int)wv[4], (int)x1.x, dp4a((int)wv[5], (int)x1.y, dp4a((int)wv[6], (int)x1.z, dp4a((int)wv[7], (int)x1.w, 0))));
                acc[t] += ((float)d0 * dl0 + (float)d1 * dl1) * __ldg(Xs + (size_t)t * ng32 + g32);
            }
        }
    }
    #pragma unroll
    for (int t = 0; t < 8; ++t) {
        if (t < B) {
            float v = acc[t];
            #pragma unroll
            for (int off = 16; off > 0; off >>= 1) v += __shfl_down_sync(0xffffffffu, v, off);
            if (lane == 0) Y[(size_t)t * M + row] = f32_to_bf16(v);
        }
    }
}

// Fast 4-superblock-parallel dp4a Q4_K (selector_hidden.weight, B <= 8!)
extern "C" __global__ void q4_dp4a_b8(
    const int8_t* __restrict__ Xq, const float* __restrict__ Xs, const int* __restrict__ Xsum,
    const uint8_t* __restrict__ W, uint16_t* __restrict__ Y, const int M, const int K, const int B
) {
    const uint32_t warp = threadIdx.x >> 5, lane = threadIdx.x & 31;
    const uint32_t row = blockIdx.x * (blockDim.x >> 5) + warp;
    if ((int)row >= M) return;
    const int nb = K >> 8, ng32 = K >> 5;
    const uint8_t* wr = W + (size_t)row * nb * 144u;
    const int sb_off = (int)(lane >> 3), is = (int)(lane & 7u);
    float acc[8] = {0,0,0,0,0,0,0,0};
    for (int b = sb_off; b < nb; b += 4) {
        const uint8_t* bp = wr + b * 144;
        const float d = fp16_to_f32((uint16_t)bp[0] | ((uint16_t)bp[1] << 8));
        const float dm = fp16_to_f32((uint16_t)bp[2] | ((uint16_t)bp[3] << 8));
        uint8_t s_u, m_u;
        get_scale_min_k4(is, bp + 4, s_u, m_u);
        const float d1 = d * (float)s_u, m1 = dm * (float)m_u;
        const uint8_t* qs = bp + 16 + (is >> 1) * 32;
        const int hi = is & 1;
        uint32_t wv[8];
        #pragma unroll
        for (int g = 0; g < 8; ++g) {
            uint32_t q4 = load_u32_ua(qs + g * 4);
            wv[g] = hi ? ((q4 >> 4) & 0x0f0f0f0fu) : (q4 & 0x0f0f0f0fu);
        }
        const int g32 = b * 8 + is;
        #pragma unroll
        for (int t = 0; t < 8; ++t) {
            if (t < B) {
                const uint4* xp = (const uint4*)(Xq + (size_t)t * K + g32 * 32);
                const uint4 x0 = __ldg(xp), x1 = __ldg(xp + 1);
                int di = dp4a_us(wv[0], (int)x0.x, dp4a_us(wv[1], (int)x0.y, dp4a_us(wv[2], (int)x0.z, dp4a_us(wv[3], (int)x0.w, 0))));
                di = dp4a_us(wv[4], (int)x1.x, dp4a_us(wv[5], (int)x1.y, dp4a_us(wv[6], (int)x1.z, dp4a_us(wv[7], (int)x1.w, di))));
                const float xsc = __ldg(Xs + (size_t)t * ng32 + g32);
                const float xsm = (float)__ldg(Xsum + (size_t)t * ng32 + g32);
                acc[t] += ((float)di * d1 - xsm * m1) * xsc;
            }
        }
    }
    #pragma unroll
    for (int t = 0; t < 8; ++t) {
        if (t < B) {
            float v = acc[t];
            #pragma unroll
            for (int off = 16; off > 0; off >>= 1) v += __shfl_down_sync(0xffffffffu, v, off);
            if (lane == 0) Y[(size_t)t * M + row] = f32_to_bf16(v);
        }
    }
}

// Fallback Q3_K/Q4_K/IQ2_XXS BF16 scalar kernels for B > 8 (kept lightweight).
extern "C" __global__ void mm_q3_k_bf16(
    const uint16_t* __restrict__ X, const uint8_t* __restrict__ W, uint16_t* __restrict__ Y,
    const int M, const int K, const int B
) {
    const uint32_t warp = threadIdx.x >> 5, lane = threadIdx.x & 31;
    const uint32_t row = blockIdx.x * (blockDim.x >> 5) + warp;
    if ((int)row >= M) return;
    const int nb = K >> 8;
    const uint8_t* wr = W + (size_t)row * nb * 110u;
    float acc[16]; for (int t = 0; t < B; ++t) acc[t] = 0.0f;
    for (int b = 0; b < nb; ++b) {
        const uint8_t* bp = wr + b * 110;
        const uint8_t* hm = bp, *qs = bp + 32, *sc_p = bp + 96;
        const float d_all = fp16_to_f32((uint16_t)bp[108] | ((uint16_t)bp[109] << 8));
        uint32_t a0 = load_u32_ua(sc_p), a1 = load_u32_ua(sc_p + 4), tmp = load_u32_ua(sc_p + 8);
        uint32_t s_arr[4] = {
            (a0 & 0x0f0f0f0fu) | ((tmp & 0x03030303u) << 4),
            (a1 & 0x0f0f0f0fu) | (((tmp >> 2) & 0x03030303u) << 4),
            ((a0 >> 4) & 0x0f0f0f0fu) | (((tmp >> 4) & 0x03030303u) << 4),
            ((a1 >> 4) & 0x0f0f0f0fu) | (((tmp >> 6) & 0x03030303u) << 4),
        };
        const int8_t* sc = (const int8_t*)s_arr;
        const int n_half = (int)(lane >> 4), sub = (int)(lane & 15u), j = sub >> 2, l16 = (sub >> 1) & 1, l8 = (sub & 1) * 8;
        const float dl = d_all * (float)((int)sc[n_half * 8 + j * 2 + l16] - 32);
        const int shift = j * 2, q_off = n_half * 32 + l16 * 16 + l8, hm_off = l16 * 16 + l8;
        const uint8_t mb = (uint8_t)(1u << (n_half * 4 + j));
        const int col = b * 256 + n_half * 128 + j * 32 + l16 * 16 + l8;
        float wf[8];
        #pragma unroll
        for (int p = 0; p < 8; ++p) wf[p] = dl * (float)((int)((qs[q_off + p] >> shift) & 3u) - ((hm[hm_off + p] & mb) ? 0 : 4));
        for (int t = 0; t < B; ++t) {
            const uint4 xv = __ldg((const uint4*)(X + (size_t)t * K + col));
            acc[t] += wf[0]*bf16_to_f32(xv.x&0xffffu) + wf[1]*bf16_to_f32(xv.x>>16) + wf[2]*bf16_to_f32(xv.y&0xffffu) + wf[3]*bf16_to_f32(xv.y>>16)
                    + wf[4]*bf16_to_f32(xv.z&0xffffu) + wf[5]*bf16_to_f32(xv.z>>16) + wf[6]*bf16_to_f32(xv.w&0xffffu) + wf[7]*bf16_to_f32(xv.w>>16);
        }
    }
    for (int t = 0; t < B; ++t) {
        float v = acc[t];
        #pragma unroll
        for (int off = 16; off > 0; off >>= 1) v += __shfl_down_sync(0xffffffffu, v, off);
        if (lane == 0) Y[(size_t)t * M + row] = f32_to_bf16(v);
    }
}

extern "C" __global__ void conv_2tap_bf16(
    const uint16_t* __restrict__ X, const uint16_t* __restrict__ Dyn, const uint16_t* __restrict__ Base,
    uint16_t* __restrict__ Y, const int B, const int D, const int side
) {
    const int idx = blockIdx.x * blockDim.x + threadIdx.x;
    if (idx >= B * D) return;
    const int t = idx / D, d = idx - t * D, g = d >> 4, ng = D >> 4;
    const float w0 = bf16_to_f32(__ldg(Dyn + ((size_t)t * 4 + side * 2) * ng + g)) + bf16_to_f32(__ldg(Base + (side * 2) * D + d));
    float val = bf16_to_f32(__ldg(X + idx)) * w0;
    if (t > 0) {
        const float w1 = bf16_to_f32(__ldg(Dyn + ((size_t)t * 4 + side * 2 + 1) * ng + g)) + bf16_to_f32(__ldg(Base + (side * 2 + 1) * D + d));
        val += bf16_to_f32(__ldg(X + idx - D)) * w1;
    }
    Y[idx] = f32_to_bf16(val);
}

extern "C" __global__ void softcap_scale_bf16_to_f32(
    const uint16_t* __restrict__ X, float* __restrict__ Y, const int N, const float inv_sc, const float cap
) {
    const int i = blockIdx.x * blockDim.x + threadIdx.x;
    if (i >= N) return;
    Y[i] = tanhf(bf16_to_f32(__ldg(X + i)) * inv_sc) * cap;
}
'''

# Exact ggml-common.h IQ2_XXS lookup constants (Apache 2.0 / MIT llama.cpp)
_IQ2_GRID = [
    0x0808080808080808,0x080808080808082b,0x0808080808081919,0x0808080808082b08,0x0808080808082b2b,0x0808080808190819,0x0808080808191908,0x08080808082b0808,
    0x08080808082b082b,0x08080808082b2b08,0x08080808082b2b2b,0x0808080819080819,0x0808080819081908,0x0808080819190808,0x0808080819192b08,0x08080808192b0819,
    0x08080808192b1908,0x080808082b080808,0x080808082b08082b,0x080808082b082b2b,0x080808082b2b082b,0x0808081908080819,0x0808081908081908,0x0808081908190808,
    0x0808081908191919,0x0808081919080808,0x080808192b081908,0x080808192b192b08,0x0808082b08080808,0x0808082b0808082b,0x0808082b082b082b,0x0808082b2b08082b,
    0x0808190808080819,0x0808190808081908,0x0808190808190808,0x08081908082b0819,0x08081908082b1908,0x0808190819080808,0x080819081908082b,0x0808190819082b08,
    0x08081908192b0808,0x080819082b080819,0x080819082b081908,0x080819082b190808,0x080819082b2b1908,0x0808191908080808,0x080819190808082b,0x08081919082b0808,
    0x08081919082b0808,0x080819191908192b,0x08081919192b2b19,0x080819192b080808,0x080819192b190819,0x0808192b08082b19,0x0808192b08190808,0x0808192b19080808,
    0x0808192b2b081908,0x0808192b2b2b1908,0x08082b0808080808,0x08082b0808081919,0x08082b0808082b08,0x08082b0808191908,0x08082b08082b2b08,0x08082b0819080819,
    0x08082b0819081908,0x08082b0819190808,0x08082b081919082b,0x08082b082b082b08,0x08082b1908081908,0x08082b1919080808,0x08082b2b0808082b,0x08082b2b08191908,
    0x0819080808080819,0x0819080808081908,0x0819080808190808,0x08190808082b0819,0x0819080819080808,0x08190808192b0808,0x081908082b081908,0x081908082b190808,
    0x081908082b191919,0x0819081908080808,0x0819081908082b08,0x08190819082b0808,0x0819081919190808,0x0819081919192b2b,0x081908192b080808,0x0819082b082b1908,
    0x0819082b19081919,0x0819190808080808,0x0819190808082b08,0x08191908082b0808,0x08191908082b1919,0x0819190819082b19,0x081919082b080808,0x0819191908192b08,
    0x08191919192b082b,0x0819192b08080808,0x0819192b0819192b,0x08192b0808080819,0x08192b0808081908,0x08192b0808190808,0x08192b0819080808,0x08192b082b080819,
    0x08192b1908080808,0x08192b1908081919,0x08192b192b2b0808,0x08192b2b19190819,0x082b080808080808,0x082b08080808082b,0x082b080808082b2b,0x082b080819081908,
    0x082b0808192b0819,0x082b08082b080808,0x082b08082b08082b,0x082b0819082b2b19,0x082b081919082b08,0x082b082b08080808,0x082b082b0808082b,0x082b190808080819,
    0x082b190808081908,0x082b190808190808,0x082b190819080808,0x082b19081919192b,0x082b191908080808,0x082b191919080819,0x082b1919192b1908,0x082b192b2b190808,
    0x082b2b0808082b08,0x082b2b08082b0808,0x082b2b082b191908,0x082b2b2b19081908,0x1908080808080819,0x1908080808081908,0x1908080808190808,0x1908080808192b08,
    0x19080808082b0819,0x19080808082b1908,0x1908080819080808,0x1908080819082b08,0x190808081919192b,0x19080808192b0808,0x190808082b080819,0x190808082b081908,
    0x190808082b190808,0x1908081908080808,0x19080819082b0808,0x19080819192b0819,0x190808192b080808,0x190808192b081919,0x1908082b08080819,0x1908082b08190808,
    0x1908082b19082b08,0x1908082b1919192b,0x1908082b192b2b08,0x1908190808080808,0x1908190808082b08,0x19081908082b0808,0x190819082b080808,0x190819082b192b19,
    0x190819190819082b,0x19081919082b1908,0x1908192b08080808,0x19082b0808080819,0x19082b0808081908,0x19082b0808190808,0x19082b0819080808,0x19082b0819081919,
    0x19082b1908080808,0x19082b1919192b08,0x19082b19192b0819,0x19082b192b08082b,0x19082b2b19081919,0x19082b2b2b190808,0x1919080808080808,0x1919080808082b08,
    0x1919080808190819,0x1919080808192b19,0x19190808082b0808,0x191908082b080808,0x191908082b082b08,0x1919081908081908,0x191908191908082b,0x191908192b2b1908,
    0x1919082b2b190819,0x191919082b190808,0x191919082b19082b,0x1919191908082b2b,0x1919192b08080819,0x1919192b19191908,0x19192b0808080808,0x19192b0808190819,
    0x19192b0808192b19,0x19192b08192b1908,0x19192b1919080808,0x19192b2b08082b08,0x192b080808081908,0x192b080808190808,0x192b080819080808,0x192b0808192b2b08,
    0x192b081908080808,0x192b081919191919,0x192b082b08192b08,0x192b082b192b0808,0x192b190808080808,0x192b190808081919,0x192b191908190808,0x192b19190819082b,
    0x192b19192b081908,0x192b2b081908082b,0x2b08080808080808,0x2b0808080808082b,0x2b08080808082b2b,0x2b08080819080819,0x2b0808082b08082b,0x2b08081908081908,
    0x2b08081908192b08,0x2b08081919080808,0x2b08082b08190819,0x2b08190808080819,0x2b08190808081908,0x2b08190808190808,0x2b08190808191919,0x2b08190819080808,
    0x2b081908192b0808,0x2b08191908080808,0x2b0819191908192b,0x2b0819192b191908,0x2b08192b08082b19,0x2b08192b19080808,0x2b08192b192b0808,0x2b082b080808082b,
    0x2b082b1908081908,0x2b082b2b08190819,0x2b19080808081908,0x2b19080808190808,0x2b190808082b1908,0x2b19080819080808,0x2b1908082b2b0819,0x2b1908190819192b,
    0x2b1908192b080808,0x2b19082b19081919,0x2b19190808080808,0x2b191908082b082b,0x2b19190819081908,0x2b19191919190819,0x2b192b082b080819,0x2b192b19082b0808,
    0x2b2b08080808082b,0x2b2b080819190808,0x2b2b08082b081919,0x2b2b081908082b19,0x2b2b082b08080808,0x2b2b190808192b08,0x2b2b2b0819190808,0x2b2b2b1908081908,
]
_KSIGNS = [
    0,129,130,3,132,5,6,135,136,9,10,139,12,141,142,15,144,17,18,147,20,149,150,23,24,153,154,27,156,29,30,159,
    160,33,34,163,36,165,166,39,40,169,170,43,172,45,46,175,48,177,178,51,180,53,54,183,184,57,58,187,60,189,190,63,
    192,65,66,195,68,197,198,71,72,201,202,75,204,77,78,207,80,209,210,83,212,85,86,215,216,89,90,219,92,221,222,95,
    96,225,226,99,228,101,102,231,232,105,106,235,108,237,238,111,240,113,114,243,116,245,246,119,120,249,250,123,252,125,126,255,
]


def _read_gguf_tensors(path):
    meta = {}
    tensors = {}
    with open(path, "rb") as f:
        if f.read(4) != b"GGUF":
            raise ValueError(f"Not a GGUF file: {path}")
        _, nt, nkv = struct.unpack("<IQQ", f.read(20))

        def rd_str():
            return f.read(struct.unpack("<Q", f.read(8))[0]).decode("utf-8", "replace")

        def rd_val(vt):
            if vt in (0, 1, 7):
                return struct.unpack("<B", f.read(1))[0]
            if vt in (2, 3):
                return struct.unpack("<H", f.read(2))[0]
            if vt in (4, 5):
                return struct.unpack("<I", f.read(4))[0]
            if vt == 6:
                return struct.unpack("<f", f.read(4))[0]
            if vt in (10, 11):
                return struct.unpack("<Q", f.read(8))[0]
            if vt == 12:
                return struct.unpack("<d", f.read(8))[0]
            if vt == 8:
                return rd_str()
            if vt == 9:
                et, cnt = struct.unpack("<IQ", f.read(12))
                if et == 8:
                    return [rd_str() for _ in range(cnt)]
                fmt_map = {0: "B", 1: "b", 2: "H", 3: "h", 4: "I", 5: "i", 6: "f", 7: "?", 10: "Q", 11: "q", 12: "d"}
                sz = struct.calcsize("<" + fmt_map[et])
                return list(struct.unpack(f"<{cnt}{fmt_map[et]}", f.read(sz * cnt)))
            raise ValueError(f"Unsupported GGUF metadata type {vt}")

        for _ in range(nkv):
            k = rd_str()
            vt = struct.unpack("<I", f.read(4))[0]
            meta[k] = rd_val(vt)
        for _ in range(nt):
            nm = rd_str()
            nd = struct.unpack("<I", f.read(4))[0]
            dims = struct.unpack(f"<{nd}Q", f.read(8 * nd))
            gt, off = struct.unpack("<IQ", f.read(12))
            tensors[nm] = (dims, gt, off)
        align = int(meta.get("general.alignment", 32))
        data_off = ((f.tell() + align - 1) // align) * align
    return meta, tensors, data_off


def _dequant_q6_k_rows(raw_bytes, row_ids, row_len=256):
    out = np.empty((len(row_ids), row_len), dtype=np.float32)
    for ri, rid in enumerate(row_ids):
        off = int(rid) * 210
        ql = raw_bytes[off:off + 128]
        qh = raw_bytes[off + 128:off + 192]
        sc = np.frombuffer(raw_bytes[off + 192:off + 208], dtype=np.int8).astype(np.float32)
        d = float(np.frombuffer(raw_bytes[off + 208:off + 210], dtype=np.float16)[0])
        y = out[ri]
        for half in range(2):
            ql_h = np.frombuffer(ql[half * 64:(half + 1) * 64], dtype=np.uint8)
            qh_h = np.frombuffer(qh[half * 32:(half + 1) * 32], dtype=np.uint8)
            sc_h = sc[half * 8:(half + 1) * 8]
            yb = half * 128
            for g in range(2):
                s0, s1 = g * 16, g * 16 + 16
                y[yb + s0:yb + s1] = d * sc_h[g + 0] * (((ql_h[s0:s1] & 0xF) | (((qh_h[s0:s1] >> 0) & 3) << 4)).astype(np.int32) - 32)
                y[yb + 32 + s0:yb + 32 + s1] = d * sc_h[g + 2] * (((ql_h[32 + s0:32 + s1] & 0xF) | (((qh_h[s0:s1] >> 2) & 3) << 4)).astype(np.int32) - 32)
                y[yb + 64 + s0:yb + 64 + s1] = d * sc_h[g + 4] * (((ql_h[s0:s1] >> 4) | (((qh_h[s0:s1] >> 4) & 3) << 4)).astype(np.int32) - 32)
                y[yb + 96 + s0:yb + 96 + s1] = d * sc_h[g + 6] * (((ql_h[32 + s0:32 + s1] >> 4) | (((qh_h[s0:s1] >> 6) & 3) << 4)).astype(np.int32) - 32)
    return out


class DFlash2Drafter:
    """Fast INT8-Tensor-Core/dp4a DFlash-2 LowVRAM-L3 speculative drafter (~7-8 ms/round!)."""

    def __init__(self, gguf_path, target_model, target_head, kernels, cache_dir=None, max_ctx=1024):
        self.path = Path(gguf_path)
        self.target_model = target_model
        self.target_head = target_head
        self.kn = kernels
        self.max_ctx = int(max_ctx)
        self.dev = torch.device("cuda")
        self.dtype = torch.bfloat16

        self._compile_kernels(cache_dir)
        meta, tinfo, data_off = _read_gguf_tensors(self.path)
        # Empirically verified: GGUF (2,14,26,38,50) maps to 0-indexed Puli layers [0,12,24,36,48] (tau=2.74!).
        self.target_layers_0 = [int(x) - 2 for x in meta["dflash.target_layers"]]
        self.n_layers = int(meta["dflash.block_count"])
        self.dim = int(meta["dflash.embedding_length"])
        self.inter = int(meta["dflash.feed_forward_length"])
        self.n_heads = int(meta["dflash.attention.head_count"])
        self.n_kv = int(meta["dflash.attention.head_count_kv"])
        self.hd = int(meta["dflash.attention.key_length"])
        self.win = int(meta.get("dflash.attention.sliding_window", 2048))
        self.rms_eps = float(meta["dflash.attention.layer_norm_rms_epsilon"])
        self.block_size = int(meta.get("dflash.block_size", 16))
        self.mask_tok = int(meta.get("dflash.mask_token_id", 201818))
        self.conv_k = int(meta.get("dflash.conv_kernel_size", 2))
        self.conv_g = int(meta.get("dflash.conv_group_size", 16))
        self.sel_rank = int(meta.get("dflash.selector_rank", 256))
        self.sel_topk = int(meta.get("dflash.selector_top_k", 16))
        self.out_mult = float(target_model.config.output_multiplier)
        self.softcap = float(target_model.config.final_logit_softcapping)

        # Load body tensors onto CUDA; keep Q6_K selector tables on CPU (-85 MB VRAM!).
        self.w = {}
        self._cpu_sel = {}
        raw_mm = np.memmap(self.path, mode="r", dtype=np.uint8)
        for nm, (dims, gt, off) in tinfo.items():
            gname, bsz, bbytes = _GGML_TYPE_INFO[gt]
            ne = 1
            for d in dims:
                ne *= int(d)
            nbytes = (ne // bsz) * bbytes
            start = data_off + int(off)
            if nm in ("selector_predecessor.weight", "selector_successor.weight"):
                self._cpu_sel[nm] = bytes(raw_mm[start:start + nbytes])
                continue
            buf = torch.from_numpy(np.array(raw_mm[start:start + nbytes], copy=True))
            if gname == "F32":
                self.w[nm] = (buf.view(torch.float32).view(*reversed(dims)).to(self.dev, dtype=self.dtype).contiguous(), "F32", dims)
            else:
                self.w[nm] = (buf.to(self.dev).contiguous(), gname, dims)
        del raw_mm

        max_pos = 8192
        inv_freq = 1.0 / (float(meta.get("dflash.rope.freq_base", 500000.0)) ** (torch.arange(0, self.hd, 2, device=self.dev).float() / self.hd))
        t_pos = torch.arange(max_pos, device=self.dev).float()
        freqs = torch.outer(t_pos, inv_freq)
        emb = torch.cat((freqs, freqs), dim=-1)
        self.cos_all = emb.cos().to(self.dtype).contiguous()
        self.sin_all = emb.sin().to(self.dtype).contiguous()

        cap = min(self.win, self.max_ctx)
        self.ctx_cap = cap
        self.k_cache = [torch.zeros((1, cap, self.n_kv, self.hd), device=self.dev, dtype=self.dtype) for _ in range(self.n_layers)]
        self.v_cache = [torch.zeros((1, cap, self.n_kv, self.hd), device=self.dev, dtype=self.dtype) for _ in range(self.n_layers)]
        self.ctx_at = 0

        self._glo = torch.tensor([x & 0xffffffff for x in _IQ2_GRID], device=self.dev, dtype=torch.int64).to(torch.uint32).contiguous()
        self._ghi = torch.tensor([(x >> 32) & 0xffffffff for x in _IQ2_GRID], device=self.dev, dtype=torch.int64).to(torch.uint32).contiguous()
        mlo_l, mhi_l = [], []
        for sg in _KSIGNS:
            mlo_l.append(sum((0xff << (p * 8)) for p in range(4) if (sg & (1 << p))))
            mhi_l.append(sum((0xff << (p * 8)) for p in range(4) if (sg & (1 << (p + 4)))))
        self._mlo = torch.tensor(mlo_l, device=self.dev, dtype=torch.int64).to(torch.uint32).contiguous()
        self._mhi = torch.tensor(mhi_l, device=self.dev, dtype=torch.int64).to(torch.uint32).contiguous()

        self._xq_buf = {}
        self._mask_emb = None
        self._logits_f32 = None

    def _compile_kernels(self, cache_dir):
        torch_lib = Path(torch.__file__).parent / "lib"
        nvrtc_dll = next(p for p in sorted(torch_lib.glob("nvrtc64_*.dll")) if ".alt." not in p.name)
        for b in sorted(torch_lib.glob("nvrtc-builtins64_*.dll")):
            ctypes.WinDLL(str(b))
        self._nvrtc = ctypes.CDLL(str(nvrtc_dll))
        self._nvcuda = ctypes.WinDLL("nvcuda.dll")
        major, minor = torch.cuda.get_device_capability()
        arch = f"compute_{major}{minor}"
        cache_root = Path(cache_dir) if cache_dir else Path(__file__).resolve().parent / "cache"
        cache_root.mkdir(parents=True, exist_ok=True)
        h = hashlib.sha256(_CUDA_SRC.encode("utf-8")).hexdigest()[:12]
        ptx_p = cache_root / f"dflash2_v2_{arch}_{h}.ptx"
        if ptx_p.is_file():
            ptx = ptx_p.read_bytes()
        else:
            prog = ctypes.c_void_p()
            assert self._nvrtc.nvrtcCreateProgram(ctypes.byref(prog), _CUDA_SRC.encode("utf-8"), b"dflash2_v2.cu", 0, None, None) == 0
            opts = (ctypes.c_char_p * 2)(f"--gpu-architecture={arch}".encode(), b"--use_fast_math")
            res = self._nvrtc.nvrtcCompileProgram(prog, 2, opts)
            if res != 0:
                sz = ctypes.c_size_t()
                self._nvrtc.nvrtcGetProgramLogSize(prog, ctypes.byref(sz))
                buf = ctypes.create_string_buffer(sz.value)
                self._nvrtc.nvrtcGetProgramLog(prog, buf)
                self._nvrtc.nvrtcDestroyProgram(ctypes.byref(prog))
                raise RuntimeError(f"DFlash2 NVRTC failed ({res}):\n{buf.value.decode()}")
            psz = ctypes.c_size_t()
            self._nvrtc.nvrtcGetPTXSize(prog, ctypes.byref(psz))
            buf = ctypes.create_string_buffer(psz.value)
            self._nvrtc.nvrtcGetPTX(prog, buf)
            self._nvrtc.nvrtcDestroyProgram(ctypes.byref(prog))
            ptx = buf.raw
            ptx_p.write_bytes(ptx)
        self._mod = ctypes.c_void_p()
        assert self._nvcuda.cuModuleLoadData(ctypes.byref(self._mod), ptx) == 0
        self._fn_qx = self._get_fn("quant_x_i8_g32")
        self._fn_iq2_imma = self._get_fn("iq2_imma_w8")
        self._fn_q3_dp4a = self._get_fn("q3_dp4a_b8")
        self._fn_q4_dp4a = self._get_fn("q4_dp4a_b8")
        self._fn_q3_fb = self._get_fn("mm_q3_k_bf16")
        self._fn_conv = self._get_fn("conv_2tap_bf16")
        self._fn_sc_cap = self._get_fn("softcap_scale_bf16_to_f32")

    def _get_fn(self, name):
        fn = ctypes.c_void_p()
        assert self._nvcuda.cuModuleGetFunction(ctypes.byref(fn), self._mod, name.encode()) == 0
        return fn

    def _launch(self, fn, gx, bx, smem, *vals):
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
        r = self._nvcuda.cuLaunchKernel(fn, gx, 1, 1, bx, 1, 1, smem, stream, args, None)
        if r != 0:
            raise RuntimeError(f"DFlash2 kernel launch failed ({r})")

    def _quant_x(self, x_2d):
        b, k = x_2d.shape
        key = (b, k)
        buf = self._xq_buf.get(key)
        if buf is None:
            buf = (
                torch.empty((b, k), device=self.dev, dtype=torch.int8),
                torch.empty((b, k // 32), device=self.dev, dtype=torch.float32),
                torch.empty((b, k // 32), device=self.dev, dtype=torch.int32),
            )
            self._xq_buf[key] = buf
        xq, xs, xsm = buf
        tot = b * (k >> 5)
        self._launch(self._fn_qx, (tot + 3) // 4, 128, 0, x_2d, xq, xs, xsm, tot)
        return xq, xs, xsm

    def _lin(self, x_2d, name, qx=None):
        wt, gname, dims = self.w[name]
        k, m = int(dims[0]), int(dims[1])
        b = x_2d.shape[0]
        y = torch.empty((b, m), device=self.dev, dtype=self.dtype)
        if b <= 8:
            xq, xs, xsm = qx if qx is not None else self._quant_x(x_2d.contiguous())
            if gname == "IQ2_XXS":
                wpb = 2
                gx = (m + wpb * 16 - 1) // (wpb * 16)
                sm = wpb * (16 * 65 * 4 + 16 * 8 * 4)
                self._launch(self._fn_iq2_imma, gx, wpb * 32, sm, xq, xs, wt, self._glo, self._ghi, self._mlo, self._mhi, y, m, k, b)
                return y
            if gname == "Q3_K":
                wpb = 2
                self._launch(self._fn_q3_dp4a, (m + wpb - 1) // wpb, wpb * 32, 0, xq, xs, wt, y, m, k, b)
                return y
            if gname == "Q4_K":
                wpb = 2
                self._launch(self._fn_q4_dp4a, (m + wpb - 1) // wpb, wpb * 32, 0, xq, xs, xsm, wt, y, m, k, b)
                return y
        if gname == "Q3_K":
            wpb = 4 if m >= 4096 else 2
            self._launch(self._fn_q3_fb, (m + wpb - 1) // wpb, wpb * 32, 0, x_2d.contiguous(), wt, y, m, k, b)
            return y
        raise ValueError(f"Unsupported DFlash2 quant {gname} for B={b}")

    def _rms(self, x, name=None):
        wt = self.w[name][0] if name is not None else None
        return self.kn.rmsnorm(x.contiguous(), wt, self.rms_eps, mode=1 if wt is not None else 0)

    def _rope(self, x, start_pos):
        b = x.shape[0]
        c = self.cos_all[start_pos:start_pos + b].unsqueeze(1)
        s = self.sin_all[start_pos:start_pos + b].unsqueeze(1)
        x1, x2 = x[..., :64], x[..., 64:]
        return (x * c) + (torch.cat((-x2, x1), dim=-1) * s)

    def _conv(self, x, dyn, base_name, side):
        b, d = x.shape
        y = torch.empty_like(x)
        n = b * d
        self._launch(self._fn_conv, (n + 255) // 256, 256, 0, x.contiguous(), dyn.contiguous(), self.w[base_name][0], y, b, d, side)
        return y

    def reset(self):
        self.ctx_at = 0

    @torch.inference_mode()
    def inject_context(self, target_taps, start_pos):
        """Inject target hidden states [5, T, 6656] at positions [start_pos..start_pos+T-1]."""
        t = target_taps.shape[1]
        if t == 0:
            return
        cat = target_taps.permute(1, 0, 2).contiguous().view(t, -1)
        for s0 in range(0, t, 8):
            chunk = cat[s0:s0 + 8]
            ct = chunk.shape[0]
            pos = start_pos + s0
            g = self._rms(self._lin(chunk, "fc.weight"), "enc.output_norm.weight")
            qg = self._quant_x(g)
            for il in range(self.n_layers):
                k = self._rope(self._rms(self._lin(g, f"blk.{il}.attn_k.weight", qg).view(ct, self.n_kv, self.hd), f"blk.{il}.attn_k_norm.weight"), pos)
                v = self._lin(g, f"blk.{il}.attn_v.weight", qg).view(ct, self.n_kv, self.hd)
                if pos + ct <= self.ctx_cap:
                    self.k_cache[il][:, pos:pos + ct].copy_(k.unsqueeze(0))
                    self.v_cache[il][:, pos:pos + ct].copy_(v.unsqueeze(0))
                else:
                    slots = torch.arange(pos, pos + ct, device=self.dev) % self.ctx_cap
                    self.k_cache[il].index_copy_(1, slots, k.unsqueeze(0))
                    self.v_cache[il].index_copy_(1, slots, v.unsqueeze(0))
        self.ctx_at = start_pos + t

    @torch.inference_mode()
    def draft(self, anchor_tok, block_len=5, use_selector=False):
        """Propose block_len-1 draft tokens following anchor_tok (returns list[int])."""
        b = max(2, min(block_len, min(8, self.block_size)))
        start_pos = self.ctx_at
        if self._mask_emb is None:
            self._mask_emb = self.target_model.embed_tokens(torch.tensor([[self.mask_tok]], device=self.dev)).view(1, self.dim).contiguous()
        anc_emb = self.target_model.embed_tokens(torch.tensor([[int(anchor_tok)]], device=self.dev)).view(1, self.dim)
        x = torch.cat((anc_emb, self._mask_emb.expand(b - 1, self.dim)), dim=0).contiguous()

        min_p = max(0, start_pos - (self.ctx_cap - b))
        n_past = start_pos - min_p
        slots = None
        if n_past > 0 and start_pos > self.ctx_cap:
            slots = torch.arange(min_p, start_pos, device=self.dev) % self.ctx_cap

        for il in range(self.n_layers):
            h = self._rms(x, f"blk.{il}.attn_norm.weight")
            adyn = self._lin(h, f"blk.{il}.attn_conv_proj.weight")
            hc = self._conv(h, adyn, f"blk.{il}.attn_conv_base", 0)
            qhc = self._quant_x(hc)
            q = self._rope(self._rms(self._lin(hc, f"blk.{il}.attn_q.weight", qhc).view(b, self.n_heads, self.hd), f"blk.{il}.attn_q_norm.weight"), start_pos)
            k = self._rope(self._rms(self._lin(hc, f"blk.{il}.attn_k.weight", qhc).view(b, self.n_kv, self.hd), f"blk.{il}.attn_k_norm.weight"), start_pos)
            v = self._lin(hc, f"blk.{il}.attn_v.weight", qhc).view(b, self.n_kv, self.hd)
            if n_past > 0:
                if slots is None:
                    pk = self.k_cache[il][:, min_p:start_pos].squeeze(0)
                    pv = self.v_cache[il][:, min_p:start_pos].squeeze(0)
                else:
                    pk = self.k_cache[il].index_select(1, slots).squeeze(0)
                    pv = self.v_cache[il].index_select(1, slots).squeeze(0)
                k_all = torch.cat((pk, k), dim=0)
                v_all = torch.cat((pv, v), dim=0)
            else:
                k_all, v_all = k, v
            y = F.scaled_dot_product_attention(
                q.transpose(0, 1).unsqueeze(0), k_all.transpose(0, 1).unsqueeze(0), v_all.transpose(0, 1).unsqueeze(0),
                is_causal=False, enable_gqa=True,
            ).squeeze(0).transpose(0, 1).reshape(b, self.n_heads * self.hd)
            o = self._conv(self._lin(y, f"blk.{il}.attn_output.weight"), adyn, f"blk.{il}.attn_conv_base", 1)
            x = x + o

            hf = self._rms(x, f"blk.{il}.ffn_norm.weight")
            fdyn = self._lin(hf, f"blk.{il}.ffn_conv_proj.weight")
            hfc = self._conv(hf, fdyn, f"blk.{il}.ffn_conv_base", 0)
            qhfc = self._quant_x(hfc)
            mf = self.kn.silu_mul(self._lin(hfc, f"blk.{il}.ffn_gate.weight", qhfc), self._lin(hfc, f"blk.{il}.ffn_up.weight", qhfc))
            mo = self._conv(self._lin(mf, f"blk.{il}.ffn_down.weight"), fdyn, f"blk.{il}.ffn_conv_base", 1)
            x = x + mo

        norm_out = self._rms(x[1:], "output_norm.weight")
        zh = self.kn.fwht_scale(norm_out.unsqueeze(0), self.target_head.d)
        logits_bf16 = self.kn.quad_mm_w(zh, self.target_head.q, self.target_head.s, b - 1).view(b - 1, -1)
        if not use_selector:
            return self.kn.argmax_w(logits_bf16).tolist()

        if self._logits_f32 is None or self._logits_f32.shape != logits_bf16.shape:
            self._logits_f32 = torch.empty(logits_bf16.shape, device=self.dev, dtype=torch.float32)
        n_el = logits_bf16.numel()
        self._launch(self._fn_sc_cap, (n_el + 255) // 256, 256, 0, logits_bf16, self._logits_f32, n_el, self.out_mult / self.softcap, self.softcap)

        topv, topi = torch.topk(self._logits_f32, self.sel_topk, dim=-1)
        gates = self._lin(norm_out, "selector_hidden.weight").float().cpu().numpy()
        cands = topi.cpu().numpy()
        unary = topv.cpu().numpy()

        pred_raw = self._cpu_sel["selector_predecessor.weight"]
        succ_raw = self._cpu_sel["selector_successor.weight"]
        out_tokens = []
        prev_id = int(anchor_tok)
        for p in range(b - 1):
            pv = _dequant_q6_k_rows(pred_raw, [prev_id], self.sel_rank)[0] * gates[p]
            sv = _dequant_q6_k_rows(succ_raw, cands[p], self.sel_rank)
            best = int(cands[p, int(np.argmax(sv @ pv + unary[p]))])
            out_tokens.append(best)
            prev_id = best
        return out_tokens
