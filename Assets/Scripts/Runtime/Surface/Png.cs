using System.IO;
using UnityEngine;

namespace Terraform.View
{
    /// <summary>
    /// Enough of a PNG writer for one RGBA image. The project does not carry the image conversion
    /// module, and neither a baked world nor a screenshot harness should be what makes it add one.
    /// </summary>
    public static class Png
    {
        public static byte[] Encode(Texture2D texture)
        {
            int w = texture.width, h = texture.height;
            Color32[] pixels = texture.GetPixels32();

            // Rows top to bottom, each led by filter byte 0; Unity's pixels run bottom to top.
            var raw = new byte[(w * 4 + 1) * h];
            int o = 0;
            for (int y = h - 1; y >= 0; y--)
            {
                raw[o++] = 0;
                for (int x = 0; x < w; x++)
                {
                    Color32 c = pixels[y * w + x];
                    raw[o++] = c.r; raw[o++] = c.g; raw[o++] = c.b; raw[o++] = c.a;
                }
            }

            byte[] zlib;
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(0x78); ms.WriteByte(0x9C);
                using (var deflate = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
                    deflate.Write(raw, 0, raw.Length);
                WriteBigEndian(ms, Adler32(raw));
                zlib = ms.ToArray();
            }

            using (var png = new MemoryStream())
            {
                png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);

                var header = new byte[13];
                PutBigEndian(header, 0, (uint)w);
                PutBigEndian(header, 4, (uint)h);
                header[8] = 8;    // bits per channel
                header[9] = 6;    // RGBA
                Chunk(png, "IHDR", header);
                Chunk(png, "IDAT", zlib);
                Chunk(png, "IEND", new byte[0]);
                return png.ToArray();
            }
        }

        static void Chunk(Stream s, string type, byte[] data)
        {
            WriteBigEndian(s, (uint)data.Length);
            byte[] name = System.Text.Encoding.ASCII.GetBytes(type);
            s.Write(name, 0, 4);
            s.Write(data, 0, data.Length);

            uint crc = Crc(0xFFFFFFFFu, name);
            crc = Crc(crc, data) ^ 0xFFFFFFFFu;
            WriteBigEndian(s, crc);
        }

        static uint[] _table;

        static uint Crc(uint crc, byte[] bytes)
        {
            if (_table == null)
            {
                _table = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    _table[n] = c;
                }
            }

            for (int i = 0; i < bytes.Length; i++) crc = _table[(crc ^ bytes[i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        static uint Adler32(byte[] bytes)
        {
            uint a = 1, b = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                a = (a + bytes[i]) % 65521u;
                b = (b + a) % 65521u;
            }
            return (b << 16) | a;
        }

        static void WriteBigEndian(Stream s, uint v)
        {
            var b = new byte[4];
            PutBigEndian(b, 0, v);
            s.Write(b, 0, 4);
        }

        static void PutBigEndian(byte[] b, int at, uint v)
        {
            b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v;
        }
    }
}
