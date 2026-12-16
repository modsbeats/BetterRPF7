// Portable command line: lzxenc <in> <out>   (used by the tests on Linux; same protocol as LzxEncoderHelper.exe)
#include "lzx_encoder.h"
#include <cstdio>
#include <fstream>
int main(int argc, char** argv) {
    if (argc < 3) { fprintf(stderr, "usage: lzxenc <in> <out>\n"); return 1; }
    std::ifstream in(argv[1], std::ios::binary | std::ios::ate);
    if (!in) return 4;
    size_t n = (size_t)in.tellg(); in.seekg(0);
    std::vector<uint8_t> src(n); in.read((char*)src.data(), n);
    std::vector<uint8_t> out;
    if (!LzxEncodeXMem(src.data(), n, out)) return 6;
    std::ofstream o(argv[2], std::ios::binary); o.write((char*)out.data(), out.size());
    return 0;
}
