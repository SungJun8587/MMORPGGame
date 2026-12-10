using System.Security.Cryptography;
using System.Text.Json;

namespace GameViewer.Launcher;

internal sealed record LauncherSettings(string Url, string Key)
{
    internal static LauncherSettings Load(string[] args)
    {
        string url, key;
        if (args.Length == 0)
        {
            var root = AppContext.BaseDirectory;
            var path = Path.Combine(root, "LauncherSettings.json");
            if (new FileInfo(path).Length > 16384) throw new IOException("Settings too large.");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var obj = doc.RootElement;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in obj.EnumerateObject())
                if (!names.Add(p.Name) || p.Name is not ("schemaVersion" or "patchUrl" or "publicKey"))
                    throw new IOException("Invalid launcher settings field.");
            if (names.Count != 3 || obj.GetProperty("schemaVersion").GetInt32() != 1 ||
                obj.GetProperty("publicKey").GetString() != "Security/patch-public.pem")
                throw new IOException("Invalid launcher settings schema.");
            url = obj.GetProperty("patchUrl").GetString() ?? "";
            key = Path.Combine(root, "Security", "patch-public.pem");
        }
        else if (args.Length == 2) { url = args[0]; key = Path.GetFullPath(args[1]); }
        else throw new ArgumentException("Usage: GameViewer.Launcher [patch-url trusted-public.pem]");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new IOException("HTTPS patch URL required (HTTP loopback only).");
        if (new FileInfo(key).Length > 16384) throw new IOException("Public key too large.");
        string pem = File.ReadAllText(key).Trim();
        if (!pem.StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal) ||
            !pem.EndsWith("-----END PUBLIC KEY-----", StringComparison.Ordinal) ||
            pem.Contains("PRIVATE KEY", StringComparison.Ordinal)) throw new IOException("Public key PEM required.");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        if (rsa.KeySize < 2048) throw new IOException("RSA key too small.");
        return new LauncherSettings(uri.AbsoluteUri, key);
    }
}
