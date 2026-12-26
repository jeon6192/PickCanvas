using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace PickCanvas
{
    // 캡처 보관용 최소 PNG 코덱이다. Avalonia 런타임 없이 Raster(위→아래 premultiplied RGBA)와 직접 변환한다.
    // 쓰기는 8비트 RGBA, 읽기는 8비트 RGB/RGBA 비인터레이스(캡처 보관본과 기존 Windows 보관본)를 지원하고 나머지는 거절한다.
    internal static class PngCodec
    {
        static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        static readonly uint[] CrcTable = BuildCrc();
        static readonly uint[][] CrcSlices = BuildCrcSlices();

        static uint[] BuildCrc()
        {
            uint[] table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        static uint[][] BuildCrcSlices()
        {
            uint[][] tables = new uint[8][];
            tables[0] = CrcTable;
            for (int slice = 1; slice < 8; slice++)
            {
                tables[slice] = new uint[256];
                for (int n = 0; n < 256; n++)
                {
                    uint c = tables[slice - 1][n];
                    tables[slice][n] = CrcTable[c & 255] ^ (c >> 8);
                }
            }
            return tables;
        }

        static uint Crc(byte[] type, byte[] data, int length)
        {
            uint c = 0xFFFFFFFFu;
            foreach (byte b in type)
                c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
            int i = 0;
            // PNG 체크섬의 바이트 의존 사슬을 8개 표로 나눈다. 압축·픽셀·파일 바이트는 바꾸지 않는다.
            for (; i <= length - 8; i += 8)
            {
                ulong block = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i, 8));
                uint low = (uint)block ^ c,
                    high = (uint)(block >> 32);
                c =
                    CrcSlices[7][low & 255]
                    ^ CrcSlices[6][(low >> 8) & 255]
                    ^ CrcSlices[5][(low >> 16) & 255]
                    ^ CrcSlices[4][low >> 24]
                    ^ CrcSlices[3][high & 255]
                    ^ CrcSlices[2][(high >> 8) & 255]
                    ^ CrcSlices[1][(high >> 16) & 255]
                    ^ CrcSlices[0][high >> 24];
            }
            for (; i < length; i++)
                c = CrcTable[(c ^ data[i]) & 255] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }

        static void Chunk(Stream output, string name, byte[] data, int length)
        {
            byte[] type = { (byte)name[0], (byte)name[1], (byte)name[2], (byte)name[3] };
            WriteInt(output, length);
            output.Write(type, 0, 4);
            output.Write(data, 0, length);
            WriteInt(output, (int)Crc(type, data, length));
        }

        static void WriteInt(Stream output, int value)
        {
            output.WriteByte((byte)(value >> 24));
            output.WriteByte((byte)(value >> 16));
            output.WriteByte((byte)(value >> 8));
            output.WriteByte((byte)value);
        }

        internal static byte[] Encode(Raster raster)
        {
            using MemoryStream output = new MemoryStream();
            EncodeTo(raster, output);
            return output.ToArray();
        }

        // 압축 결과 전체를 복제하지 않고 고정 크기 IDAT 청크로 전달한다. output 수명은 호출자가 소유한다.
        internal static void EncodeTo(
            Raster raster,
            Stream output,
            CancellationToken cancellation = default,
            CompressionLevel compression = CompressionLevel.Fastest
        )
        {
            raster.Validate();
            cancellation.ThrowIfCancellationRequested();
            int w = raster.W,
                h = raster.H;
            output.Write(Signature, 0, Signature.Length);
            byte[] header = new byte[13];
            header[0] = (byte)(w >> 24);
            header[1] = (byte)(w >> 16);
            header[2] = (byte)(w >> 8);
            header[3] = (byte)w;
            header[4] = (byte)(h >> 24);
            header[5] = (byte)(h >> 16);
            header[6] = (byte)(h >> 8);
            header[7] = (byte)h;
            header[8] = 8;
            header[9] = 6;
            Chunk(output, "IHDR", header, header.Length);
            byte[] row = new byte[1 + w * 4];
            using IdatStream chunks = new IdatStream(output);
            using (ZLibStream z = new ZLibStream(chunks, compression, true))
            {
                for (int y = 0; y < h; y++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    row[0] = 0;
                    int source = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int i = source + x * 4,
                            o = 1 + x * 4;
                        byte alpha = raster.Data[i + 3];
                        if (alpha == 255 || alpha == 0)
                        {
                            row[o] = raster.Data[i];
                            row[o + 1] = raster.Data[i + 1];
                            row[o + 2] = raster.Data[i + 2];
                        }
                        else
                        {
                            row[o] = Unpremul(raster.Data[i], alpha);
                            row[o + 1] = Unpremul(raster.Data[i + 1], alpha);
                            row[o + 2] = Unpremul(raster.Data[i + 2], alpha);
                        }
                        row[o + 3] = alpha;
                    }
                    z.Write(row, 0, row.Length);
                }
            }
            chunks.Flush();
            cancellation.ThrowIfCancellationRequested();
            Chunk(output, "IEND", Array.Empty<byte>(), 0);
        }

        sealed class IdatStream : Stream
        {
            readonly Stream output;
            readonly byte[] buffer = new byte[64 * 1024];
            int count;

            internal IdatStream(Stream output)
            {
                this.output = output;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] source, int offset, int length)
            {
                while (length > 0)
                {
                    int take = Math.Min(length, buffer.Length - count);
                    Buffer.BlockCopy(source, offset, buffer, count, take);
                    count += take;
                    offset += take;
                    length -= take;
                    if (count == buffer.Length)
                        Flush();
                }
            }

            public override void Flush()
            {
                if (count == 0)
                    return;
                Chunk(output, "IDAT", buffer, count);
                count = 0;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }

        static byte Unpremul(byte c, byte a)
        {
            return (byte)Math.Min(255, (c * 255 + a / 2) / a);
        }

        static byte Premul(byte c, byte a)
        {
            return (byte)((c * a + 127) / 255);
        }

        internal static Raster Decode(byte[] png)
        {
            if (png == null || png.Length < 33)
                throw new InvalidDataException("PNG 데이터가 올바르지 않습니다.");
            for (int i = 0; i < 8; i++)
                if (png[i] != Signature[i])
                    throw new InvalidDataException("PNG 서명이 올바르지 않습니다.");
            int pos = 8,
                w = 0,
                h = 0,
                colorType = -1;
            bool header = false;
            using (MemoryStream idat = new MemoryStream())
            {
                while (pos + 12 <= png.Length)
                {
                    long length =
                        ((long)png[pos] << 24) | ((long)png[pos + 1] << 16) | ((long)png[pos + 2] << 8) | png[pos + 3];
                    if (length < 0 || pos + 12 + length > png.Length)
                        throw new InvalidDataException("PNG 청크 길이가 올바르지 않습니다.");
                    string name = new string(
                        new[] { (char)png[pos + 4], (char)png[pos + 5], (char)png[pos + 6], (char)png[pos + 7] }
                    );
                    int data = pos + 8;
                    if (name == "IHDR")
                    {
                        if (length != 13)
                            throw new InvalidDataException("PNG 헤더가 올바르지 않습니다.");
                        w = (png[data] << 24) | (png[data + 1] << 16) | (png[data + 2] << 8) | png[data + 3];
                        h = (png[data + 4] << 24) | (png[data + 5] << 16) | (png[data + 6] << 8) | png[data + 7];
                        if (
                            png[data + 8] != 8
                            || (png[data + 9] != 2 && png[data + 9] != 6)
                            || png[data + 10] != 0
                            || png[data + 11] != 0
                            || png[data + 12] != 0
                        )
                            throw new NotSupportedException(
                                "지원하지 않는 PNG 형식입니다(8비트 RGB/RGBA 비인터레이스만 지원)."
                            );
                        colorType = png[data + 9];
                        header = true;
                        ImageLimits.ByteCount(w, h);
                    }
                    else if (name == "IDAT")
                        idat.Write(png, data, (int)length);
                    else if (name == "IEND")
                        break;
                    pos = data + (int)length + 4;
                }
                if (!header)
                    throw new InvalidDataException("PNG 헤더가 없습니다.");
                int channels = colorType == 6 ? 4 : 3,
                    stride = w * channels;
                byte[] pixels = new byte[w * h * 4];
                byte[] prior = new byte[stride],
                    current = new byte[stride];
                idat.Position = 0;
                using (ZLibStream z = new ZLibStream(idat, CompressionMode.Decompress))
                {
                    for (int y = 0; y < h; y++)
                    {
                        int filter = z.ReadByte();
                        if (filter < 0 || filter > 4)
                            throw new InvalidDataException("PNG 필터가 올바르지 않습니다.");
                        int read = 0;
                        while (read < stride)
                        {
                            int n = z.Read(current, read, stride - read);
                            if (n <= 0)
                                throw new InvalidDataException("PNG 데이터가 잘렸습니다.");
                            read += n;
                        }
                        for (int i = 0; i < stride; i++)
                        {
                            int a = i >= channels ? current[i - channels] : 0,
                                b = prior[i],
                                c = i >= channels ? prior[i - channels] : 0,
                                x = current[i];
                            switch (filter)
                            {
                                case 1:
                                    x += a;
                                    break;
                                case 2:
                                    x += b;
                                    break;
                                case 3:
                                    x += (a + b) / 2;
                                    break;
                                case 4:
                                {
                                    int p = a + b - c,
                                        pa = Math.Abs(p - a),
                                        pb = Math.Abs(p - b),
                                        pc = Math.Abs(p - c);
                                    x += (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
                                    break;
                                }
                            }
                            current[i] = (byte)x;
                        }
                        for (int px = 0; px < w; px++)
                        {
                            int s = px * channels,
                                o = (y * w + px) * 4;
                            byte alpha = channels == 4 ? current[s + 3] : (byte)255;
                            pixels[o] = alpha == 255 ? current[s] : Premul(current[s], alpha);
                            pixels[o + 1] = alpha == 255 ? current[s + 1] : Premul(current[s + 1], alpha);
                            pixels[o + 2] = alpha == 255 ? current[s + 2] : Premul(current[s + 2], alpha);
                            pixels[o + 3] = alpha;
                        }
                        byte[] swap = prior;
                        prior = current;
                        current = swap;
                    }
                }
                return Raster.Own(w, h, pixels);
            }
        }
    }
}
