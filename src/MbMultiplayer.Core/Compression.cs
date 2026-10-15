using System.IO;
using System.IO.Compression;

namespace MbMultiplayer.Core
{
    public static class Compression
    {
        /// <summary>Fastest level: a 33 MB campaign snapshot must not stall the host for long.</summary>
        public static byte[] Deflate(byte[] data)
        {
            using (var output = new MemoryStream())
            {
                using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
                {
                    deflate.Write(data, 0, data.Length);
                }
                return output.ToArray();
            }
        }

        public static byte[] Inflate(byte[] data, int expectedLength)
        {
            var result = new byte[expectedLength];
            using (var input = new MemoryStream(data))
            using (var inflate = new DeflateStream(input, CompressionMode.Decompress))
            {
                int read = 0;
                while (read < expectedLength)
                {
                    int n = inflate.Read(result, read, expectedLength - read);
                    if (n == 0) throw new InvalidDataException($"Inflated {read} of {expectedLength} bytes");
                    read += n;
                }
            }
            return result;
        }
    }
}
