using System.Text;
using ZstdSharp;

namespace C26Customizer.BlobsetEngine;

/// <summary>
/// Rebuilds a mini-TXPK texture file from a replacement DDS — the inverse of
/// <see cref="TextureExtractor"/>. Output layout is always the game's
/// "main uncompressed + vram ZSTD-chunked" variant:
///   [mini-TXPK header (plain)][chunked DDS: [u32 totalSize][zstd frame] …]
/// The blobset header entry must then be patched with:
///   main comp = uncomp = header length; vram comp = chunked bytes,
///   vram uncomp = raw DDS length — returned as <see cref="HeaderSizes"/>.
/// </summary>
public static class TexturePacker
{
    private const int ChunkSize = 262144; // 256 KiB, matches Blobset Tools' injector

    /// <summary>
    /// Builds the replacement game file. The original file provides the asset
    /// path and image type (kept verbatim); the new DDS provides dimensions
    /// and pixel data.
    /// </summary>
    public static (byte[] FileBytes, HeaderSizes Sizes) Repack(byte[] originalFile, byte[] newDds)
    {
        // ── Recover the original mini-TXPK header ────────────────────────
        byte[] origHeader = ReadHeader(originalFile);

        uint imageType = BitConverter.ToUInt32(origHeader, 8);
        int pathEnd    = Array.IndexOf(origHeader, (byte)0, 20);
        if (pathEnd < 0) throw new InvalidDataException("Original texture header has no path terminator");
        byte[] pathBytes = origHeader[20..pathEnd];

        // ── Dimensions from the DDS header (dwHeight @12, dwWidth @16) ───
        if (newDds.Length < 128 || BitConverter.ToUInt32(newDds, 0) != 0x20534444) // "DDS "
            throw new InvalidDataException("Replacement file is not a DDS image");
        uint height = BitConverter.ToUInt32(newDds, 12);
        uint width  = BitConverter.ToUInt32(newDds, 16);

        // ── New header ────────────────────────────────────────────────────
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(width);
        bw.Write(height);
        bw.Write(imageType);
        bw.Write(20u);                    // path offset — constant
        bw.Write((uint)newDds.Length);    // DDS data size (PC variant)
        bw.Write(pathBytes);
        bw.Write((byte)0);
        int headerLen = (int)ms.Length;

        // ── DDS data as ZSTD chunks ───────────────────────────────────────
        using var compressor = new Compressor();
        compressor.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_dictIDFlag, 1);
        compressor.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
        compressor.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_compressionLevel, 3);

        int chunkedBytes = 0;
        for (int offset = 0; offset < newDds.Length; offset += ChunkSize)
        {
            int len = Math.Min(ChunkSize, newDds.Length - offset);
            byte[] frame = compressor.Wrap(newDds.AsSpan(offset, len)).ToArray();
            bw.Write(frame.Length + 4);
            bw.Write(frame);
            chunkedBytes += frame.Length + 4;
        }
        bw.Flush();

        var sizes = new HeaderSizes(headerLen, headerLen, chunkedBytes, newDds.Length);
        return (ms.ToArray(), sizes);
    }

    // Original header: plain at the start of the file, or (when the main part
    // is compressed) inside the first [u32 totalSize][zstd frame] chunk.
    private static byte[] ReadHeader(byte[] originalFile)
    {
        if (originalFile.Length >= 24 &&
            BitConverter.ToInt32(originalFile, 20) == TextureExtractor.MagicConv)
            return originalFile;

        int total = BitConverter.ToInt32(originalFile, 0);
        if (total >= 8 && total <= originalFile.Length)
        {
            byte[] header = TextureExtractor.MaybeDecompress(originalFile[4..total]);
            if (header.Length >= 24 && BitConverter.ToInt32(header, 20) == TextureExtractor.MagicConv)
                return header;
        }

        throw new InvalidDataException("Original game file is not a mini-TXPK texture");
    }
}
