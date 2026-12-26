using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BitMiracle.LibTiff.Classic;
using SkiaSharp;

namespace PickCanvas
{
    // BMP/GIF는 스트림에 바로 쓴다. TIFF만 BSD 라이선스의 공통 managed 코덱을 쓴다.
    internal static class ImageCodec
    {
        internal static bool IsTiff(Stream stream)
        {
            long position = stream.Position;
            int a = stream.ReadByte(),
                b = stream.ReadByte(),
                c = stream.ReadByte(),
                d = stream.ReadByte();
            stream.Position = position;
            return (a == 'I' && b == 'I' && c == 42 && d == 0) || (a == 'M' && b == 'M' && c == 0 && d == 42);
        }

        sealed class BorrowedTiffStream : TiffStream
        {
            public override void Close(object data) { }

            public override void Write(object data, byte[] buffer, int offset, int count)
            {
                Stream stream = (Stream)data;
                ImageLimits.CheckFileLength(stream.Position + count);
                base.Write(data, buffer, offset, count);
            }
        }

        // 투명도를 유지하고 품질 100%는 무손실로 저장한다. 쓰기 오류가 네이티브 콜백을 지나지 않게 메모리에 먼저 만든다.
        internal static byte[] EncodeWebp(Raster image, double quality)
        {
            GCHandle pinned = GCHandle.Alloc(image.Data, GCHandleType.Pinned);
            try
            {
                using SKPixmap pixels = new SKPixmap(
                    new SKImageInfo(image.W, image.H, SKColorType.Rgba8888, SKAlphaType.Premul),
                    pinned.AddrOfPinnedObject(),
                    image.W * 4
                );
                bool lossless = quality >= 1;
                using SKData encoded = pixels.Encode(
                    new SKWebpEncoderOptions(
                        lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy,
                        lossless ? 75 : (float)(quality * 100)
                    )
                );
                if (encoded == null)
                    throw new IOException("WebP 이미지를 만들지 못했습니다.");
                return encoded.ToArray();
            }
            finally
            {
                pinned.Free();
            }
        }

        internal static Raster ReadTiff(Stream stream)
        {
            using (Tiff tiff = Tiff.ClientOpen("PickCanvas image", "r", stream, new BorrowedTiffStream()))
            {
                if (tiff == null)
                    throw new InvalidDataException("TIFF 이미지가 손상되었습니다.");
                FieldValue[] width = tiff.GetField(TiffTag.IMAGEWIDTH),
                    height = tiff.GetField(TiffTag.IMAGELENGTH);
                if (width == null || height == null)
                    throw new InvalidDataException("TIFF 크기가 없습니다.");
                int w = width[0].ToInt(),
                    h = height[0].ToInt(),
                    n = ImageLimits.ByteCount(w, h);
                int block = tiff.IsTiled() ? tiff.TileSize() : tiff.StripSize();
                if (block < 0)
                    throw new InvalidDataException("TIFF 블록 크기가 올바르지 않습니다.");
                ImageLimits.Reserve(Document.WorkspaceBytes + n * 2L + block);
                int[] rgba = new int[n / 4];
                if (!tiff.ReadRGBAImageOriented(w, h, rgba, Orientation.TOPLEFT, true))
                    throw new InvalidDataException("TIFF 픽셀을 읽지 못했습니다.");
                byte[] bytes = new byte[n];
                // LibTiff의 RGBA 결과는 associated alpha다. 다시 premultiply하지 않는다.
                for (int i = 0; i < rgba.Length; i++)
                {
                    int pixel = rgba[i],
                        offset = i * 4;
                    bytes[offset] = (byte)Tiff.GetR(pixel);
                    bytes[offset + 1] = (byte)Tiff.GetG(pixel);
                    bytes[offset + 2] = (byte)Tiff.GetB(pixel);
                    bytes[offset + 3] = (byte)Tiff.GetA(pixel);
                }
                return Raster.Own(w, h, bytes);
            }
        }

        internal static void Write(Raster image, Stream stream, string format)
        {
            image.Validate();
            switch (format)
            {
                case "BMP":
                    WriteBmp(image, stream);
                    break;
                case "GIF":
                    WriteGif(image, stream);
                    break;
                case "TIF":
                case "TIFF":
                    WriteTiff(image, stream);
                    break;
                default:
                    throw new NotSupportedException("지원하지 않는 이미지 저장 형식입니다: " + format);
            }
        }

        static void WriteTiff(Raster image, Stream stream)
        {
            using (Tiff tiff = Tiff.ClientOpen("PickCanvas image", "w", stream, new BorrowedTiffStream()))
            {
                if (tiff == null)
                    throw new IOException("TIFF 저장 스트림을 열지 못했습니다.");
                if (
                    !tiff.SetField(TiffTag.IMAGEWIDTH, image.W)
                    || !tiff.SetField(TiffTag.IMAGELENGTH, image.H)
                    || !tiff.SetField(TiffTag.SAMPLESPERPIXEL, 4)
                    || !tiff.SetField(TiffTag.BITSPERSAMPLE, 8)
                    || !tiff.SetField(TiffTag.ORIENTATION, Orientation.TOPLEFT)
                    || !tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG)
                    || !tiff.SetField(TiffTag.PHOTOMETRIC, Photometric.RGB)
                    || !tiff.SetField(TiffTag.COMPRESSION, Compression.LZW)
                    || !tiff.SetField(TiffTag.EXTRASAMPLES, 1, new ExtraSample[] { ExtraSample.ASSOCALPHA })
                    || !tiff.SetField(TiffTag.ROWSPERSTRIP, Math.Max(1, 8192 / (image.W * 4)))
                )
                    throw new IOException("TIFF 저장 태그를 설정하지 못했습니다.");
                for (int y = 0; y < image.H; y++)
                    if (!tiff.WriteScanline(image.Data, y * image.W * 4, y, 0))
                        throw new IOException("TIFF 픽셀을 저장하지 못했습니다.");
                // WriteDirectory는 픽셀/디렉터리를 쓰고 새 페이지 상태로 초기화한다.
                // 그 뒤 FlushData는 BEENWRITING이 없어 false이므로 다시 Flush하지 않는다.
                if (!tiff.WriteDirectory())
                    throw new IOException("TIFF 저장을 마무리하지 못했습니다.");
            }
        }

        static void WriteBmp(Raster image, Stream stream)
        {
            int stride = (image.W * 3 + 3) & ~3,
                length = stride * image.H;
            using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write((ushort)0x4d42);
                writer.Write(54 + length);
                writer.Write(0);
                writer.Write(54);
                writer.Write(40);
                writer.Write(image.W);
                writer.Write(image.H);
                writer.Write((ushort)1);
                writer.Write((ushort)24);
                writer.Write(0);
                writer.Write(length);
                writer.Write(3780);
                writer.Write(3780);
                writer.Write(0);
                writer.Write(0);
                byte[] row = new byte[stride];
                for (int y = image.H - 1; y >= 0; y--)
                {
                    for (int x = 0; x < image.W; x++)
                    {
                        int source = (y * image.W + x) * 4,
                            target = x * 3,
                            white = 255 - image.Data[source + 3];
                        row[target] = (byte)Math.Min(255, image.Data[source + 2] + white);
                        row[target + 1] = (byte)Math.Min(255, image.Data[source + 1] + white);
                        row[target + 2] = (byte)Math.Min(255, image.Data[source] + white);
                    }
                    writer.Write(row);
                }
            }
        }

        static int StraightColor(byte[] data, int i)
        {
            int alpha = data[i + 3];
            if (alpha == 0)
                return 0;
            int r = Math.Min(255, (data[i] * 255 + alpha / 2) / alpha),
                g = Math.Min(255, (data[i + 1] * 255 + alpha / 2) / alpha),
                b = Math.Min(255, (data[i + 2] * 255 + alpha / 2) / alpha);
            return (r << 16) | (g << 8) | b;
        }

        static void WriteGif(Raster image, Stream stream)
        {
            bool transparent = false;
            for (int i = 3; i < image.Data.Length; i += 4)
                if (image.Data[i] < 128)
                {
                    transparent = true;
                    break;
                }
            int firstColor = transparent ? 1 : 0;
            int[] palette = new int[256];
            Dictionary<int, byte> colors = new Dictionary<int, byte>();
            bool quantized = false;
            for (int i = 0; i < image.Data.Length; i += 4)
            {
                if (image.Data[i + 3] < 128)
                    continue;
                int color = StraightColor(image.Data, i);
                if (colors.ContainsKey(color))
                    continue;
                if (colors.Count == 256 - firstColor)
                {
                    quantized = true;
                    break;
                }
                byte index = (byte)(colors.Count + firstColor);
                colors.Add(color, index);
                palette[index] = color;
            }
            if (quantized)
            {
                for (int i = 0; i < 256; i++)
                    palette[i] = (((i >> 5) * 255 / 7) << 16) | ((((i >> 2) & 7) * 255 / 7) << 8) | ((i & 3) * 255 / 3);
                if (transparent)
                    palette[1] = 0;
            }
            using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(Encoding.ASCII.GetBytes("GIF89a"));
                writer.Write((ushort)image.W);
                writer.Write((ushort)image.H);
                writer.Write((byte)0xf7);
                writer.Write((byte)0);
                writer.Write((byte)0);
                foreach (int color in palette)
                {
                    writer.Write((byte)(color >> 16));
                    writer.Write((byte)(color >> 8));
                    writer.Write((byte)color);
                }
                writer.Write(new byte[] { 0x21, 0xf9, 4, (byte)(transparent ? 1 : 0), 0, 0, 0, 0 });
                writer.Write((byte)0x2c);
                writer.Write((ushort)0);
                writer.Write((ushort)0);
                writer.Write((ushort)image.W);
                writer.Write((ushort)image.H);
                writer.Write((byte)0);
                writer.Write((byte)8);
                GifCodes codes = new GifCodes(writer);
                // 128픽셀마다 사전을 초기화해 코드 폭이 항상 9비트 안에 머문다.
                for (int i = 0, pixel = 0; i < image.Data.Length; i += 4, pixel++)
                {
                    if ((pixel & 127) == 0)
                        codes.Write(256);
                    int index = 0;
                    if (image.Data[i + 3] >= 128)
                    {
                        int color = StraightColor(image.Data, i);
                        if (!quantized)
                            index = colors[color];
                        else
                        {
                            index = ((color >> 16) & 0xe0) | ((color >> 11) & 0x1c) | ((color >> 6) & 3);
                            if (transparent)
                            {
                                if (index == 0)
                                    index = 1;
                                else if (index == 1)
                                    index = 2;
                            }
                        }
                    }
                    codes.Write(index);
                }
                codes.Write(257);
                codes.Finish();
                writer.Write((byte)0x3b);
            }
        }

        sealed class GifCodes
        {
            readonly BinaryWriter writer;
            readonly byte[] block = new byte[255];
            int count,
                bits,
                pending;

            internal GifCodes(BinaryWriter target)
            {
                writer = target;
            }

            void Byte(byte value)
            {
                block[count++] = value;
                if (count == block.Length)
                    Flush();
            }

            void Flush()
            {
                if (count == 0)
                    return;
                writer.Write((byte)count);
                writer.Write(block, 0, count);
                count = 0;
            }

            internal void Write(int code)
            {
                pending |= code << bits;
                bits += 9;
                while (bits >= 8)
                {
                    Byte((byte)pending);
                    pending >>= 8;
                    bits -= 8;
                }
            }

            internal void Finish()
            {
                if (bits > 0)
                    Byte((byte)pending);
                Flush();
                writer.Write((byte)0);
            }
        }
    }
}
