using System.Security.Cryptography;
using System.Text;
using KingdomStackServer.Api.Storage;

internal static class Bundle
{
    internal const string Editor = "95542ff4fdafb76f3f34d8010f5c4cc01e132575";
    internal const string Digest = "6fb4730460c25f00dbeca9155cf081b12cb85aa96e97dfc2408e70b667c79e1f";
    private static readonly string[] Files = ["assets/ARCADECLASSIC-B3iZDITb.TTF", "assets/index-4WsqRlmW.css", "assets/index-APRfkRN4.js", "index.html"];
    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static void Verify(Dictionary<string, byte[]> files)
    {
        var manifest = string.Concat(Files.Select(name => Hash(files[name]) + "  " + name + "\n"));
        if (Hash(Encoding.UTF8.GetBytes(manifest)) != Digest) throw new InvalidDataException();
    }

    internal static Dictionary<string, byte[]> Read(string path)
    {
        var files = Files.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(path, name)));
        // Vite can leave CR CR LF at the removed module tag on Windows.
        // Verify and upload the same canonical LF bytes as a clean Linux build.
        files["index.html"] = Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(
            Encoding.UTF8.GetString(files["index.html"]), @"\r+\n", "\n"));
        Verify(files);
        return files;
    }

    internal static async Task CheckStore(IBlobStore store, Dictionary<string, byte[]>? upload = null)
    {
        if (upload != null) Verify(upload);
        var stored = new Dictionary<string, byte[]>();
        foreach (var name in Files)
        {
            var key = "admin-ui/" + name;
            if (upload != null)
            {
                try { await store.UploadAsync(key, upload[name], new BlobWriteOptions("application/octet-stream", null, BlobWriteCondition.IfNotExists), default); }
                catch (BlobConditionFailedException) { } // Retry only if the existing bytes match.
            }
            var blob = await store.DownloadAsync(key, default) ?? throw new InvalidDataException();
            stored[name] = blob.Content.ToArray();
            if (upload != null && !stored[name].SequenceEqual(upload[name])) throw new InvalidDataException();
        }
        Verify(stored);
    }
}
