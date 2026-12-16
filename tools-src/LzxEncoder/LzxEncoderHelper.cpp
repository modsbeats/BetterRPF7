// LzxEncoderHelper.cpp
//
// 32-bit helper (build in the Win32/x86 configuration). Its only
// job is to load xcompress_cpp.dll (which CAN be loaded in an
// x86 process) and use LZXinit/LZXdecompress... in this case, LZX*compress*, to
// produce an Xenon-compatible LZX bitstream from an
// uncompressed input file.
//
// Usage:  LzxEncoderHelper.exe <input.bin> <output.lzx>
//
// Note: xcompress_cpp.dll (the one you uploaded) exposes LZXinit/LZXdecompress
// for DEcompression. For real compression compatible with XMemCompress
// xcompress.dll is needed (Microsoft's official XCompress wrapper,
// also uploaded) via XMemCreateCompressionContext/XMemCompress, which is
// the path we already left wired up below (it matches
// Compression.LZX.pas of GTA-V-Console-Texture-Editor, Codec=0).
#include <windows.h>
#include "lzx_encoder.h"
#include <cstdio>
#include <cstdint>
#include <vector>
#include <fstream>
#include <cwchar>

enum XMEMCODEC_TYPE { XMEMCODEC_DEFAULT = 0, XMEMCODEC_LZX = 1 };

struct XMEMCODEC_PARAMETERS_LZX {
    int Flags;
    int WindowSize;
    int CompressionPartitionSize;
};

typedef HRESULT(WINAPI* PFN_XMemCreateCompressionContext)(XMEMCODEC_TYPE, void*, int, int*);
typedef void   (WINAPI* PFN_XMemDestroyCompressionContext)(int);
typedef HRESULT(WINAPI* PFN_XMemResetCompressionContext)(int);
typedef HRESULT(WINAPI* PFN_XMemCompress)(int, void*, int*, void*, int);

static const int XMEMCOMPRESS_STREAM = 0x00000001;

// Returns 0 on success. Any failure here is NOT fatal: the built-in encoder takes over.
static int TryXCompress(const std::vector<uint8_t>& src, std::vector<uint8_t>& dst) {
    HMODULE hXCompress = LoadLibraryW(L"xcompress.dll");
    if (!hXCompress) { fwprintf(stderr, L"note: xcompress.dll not loaded, using the built-in LZX encoder\n"); return 2; }

    auto pCreate   = (PFN_XMemCreateCompressionContext)GetProcAddress(hXCompress, "XMemCreateCompressionContext");
    auto pDestroy  = (PFN_XMemDestroyCompressionContext)GetProcAddress(hXCompress, "XMemDestroyCompressionContext");
    auto pReset    = (PFN_XMemResetCompressionContext)GetProcAddress(hXCompress, "XMemResetCompressionContext");
    auto pCompress = (PFN_XMemCompress)GetProcAddress(hXCompress, "XMemCompress");
    if (!pCreate || !pDestroy || !pReset || !pCompress) {
        fwprintf(stderr, L"note: xcompress.dll lacks the expected functions, using the built-in LZX encoder\n");
        FreeLibrary(hXCompress); return 3;
    }

    // WindowSize is a SIZE IN BYTES (65536). With these parameters the stream is byte-identical to Rockstar's.
    XMEMCODEC_PARAMETERS_LZX params = {};
    params.Flags = 0; params.WindowSize = 65536; params.CompressionPartitionSize = 256 * 1024;

    int ctx = 0;
    if (FAILED(pCreate(XMEMCODEC_LZX, &params, XMEMCOMPRESS_STREAM, &ctx))) {
        fwprintf(stderr, L"note: XMemCreateCompressionContext failed, using the built-in LZX encoder\n");
        FreeLibrary(hXCompress); return 5;
    }
    pReset(ctx);
    dst.assign(src.size() * 2 + 4096, 0);
    int dstSize = (int)dst.size();
    HRESULT hr = pCompress(ctx, dst.data(), &dstSize, (void*)src.data(), (int)src.size());
    pDestroy(ctx);
    FreeLibrary(hXCompress);
    if (FAILED(hr) || dstSize <= 0) { fwprintf(stderr, L"note: XMemCompress failed, using the built-in LZX encoder\n"); return 6; }
    dst.resize(dstSize);
    return 0;
}

int wmain(int argc, wchar_t** argv) {
    if (argc < 3) {
        fwprintf(stderr, L"Usage: LzxEncoderHelper.exe <in> <out> [--builtin]\n");
        return 1;
    }
    bool forceBuiltin = argc > 3 && wcscmp(argv[3], L"--builtin") == 0;

    std::ifstream in(argv[1], std::ios::binary | std::ios::ate);
    if (!in) { fwprintf(stderr, L"Could not open the input\n"); return 4; }
    size_t inSize = (size_t)in.tellg();
    in.seekg(0);
    std::vector<uint8_t> src(inSize);
    in.read((char*)src.data(), inSize);

    std::vector<uint8_t> dst;
    bool ok = !forceBuiltin && TryXCompress(src, dst) == 0;
    if (!ok && !LzxEncodeXMem(src.data(), src.size(), dst)) {
        fwprintf(stderr, L"The built-in LZX encoder failed\n");
        return 6;
    }

    std::ofstream out(argv[2], std::ios::binary);
    out.write((char*)dst.data(), dst.size());
    return out ? 0 : 7;
}
