using System.IO.Compression;
using System.Text;

namespace Gml.Web.Api.Core.Services;

public class CompressionService
{
    /// <param name="limit">Stops a small archive which unpacks into gigabytes.</param>
    public static async Task<string> Uncompress(byte[] compressedData, int limit)
    {
        using var compressedStream = new MemoryStream(compressedData);
        using var decompressionStream = new GZipStream(compressedStream, CompressionMode.Decompress);
        using var decompressedStream = new MemoryStream();
        var buffer = new byte[81920];
        int read;

        while ((read = await decompressionStream.ReadAsync(buffer)) > 0 && decompressedStream.Length < limit)
            decompressedStream.Write(buffer, 0, read);

        return Encoding.UTF8.GetString(decompressedStream.ToArray());
    }
}
