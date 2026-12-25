#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
resources=$(realpath ../resources)
dotnet publish engine/Cli -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "$resources/engine"
make -C luajit -j4 BUILDMODE=static
cp luajit/src/luajit "$resources/luatools/"
cp -r luajit/src/jit "$resources/luatools/"
cd decompiler
g++ -std=c++20 -fpermissive -funsigned-char -fno-strict-aliasing -static-libgcc -static-libstdc++ main.cpp */*.cpp -o "$resources/luatools/luajit-decompiler-v2"
