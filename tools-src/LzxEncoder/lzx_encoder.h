// lzx_encoder.h - self-contained LZX (window 2^16) encoder producing the Xbox 360 "XMem" chunk stream.
// Needs no xcompress.dll: used as a fallback by LzxEncoderHelper.exe and by the tests.
//
// Stream layout (identical to what XMemCompress emits and what LibertyV/BetterRPF7 decode):
//   chunk := [u16 BE inSize]                      if the chunk decodes to 0x8000 bytes
//          | [0xFF][u16 BE outSize][u16 BE inSize]  otherwise (last, shorter chunk)
//   chunk payload := one LZX frame (32768 output bytes), padded to a 16-bit boundary.
// Every frame is one verbatim block with its own Huffman trees; matches never cross frame borders.
#pragma once
#include <cstdint>
#include <cstddef>
#include <vector>

bool LzxEncodeXMem(const uint8_t* data, size_t size, std::vector<uint8_t>& out);
