@echo off
rem Builds native\bin\lzx.dll (x64) used for Xbox 360 LZX decompression. Run from a "x64 Native Tools Command Prompt for VS".
if not exist bin mkdir bin
cl /nologo /O2 /LD lzx\lzx.c /Fe:bin\lzx.dll /Fo:bin\
