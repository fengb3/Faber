using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Faber.Drivers.Bambu;

// Session-local Digest state. Only created after the printer certificate has been verified.
internal sealed class RtspDigest
{
    private readonly string realm;
    private readonly string nonce;
    private readonly string? opaque;
    private readonly string ha1;
    private readonly bool useQop;
    private readonly bool explicitAlgorithm;
    private uint nonceCount;

    public RtspDigest(string? challenge, string accessCode)
    {
        if (challenge?.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase) != true)
            throw InvalidChallenge();

        var parameters = Parse(challenge[7..]);
        realm = parameters.GetValueOrDefault("realm") ?? throw InvalidChallenge();
        nonce = parameters.GetValueOrDefault("nonce") ?? throw InvalidChallenge();
        opaque = parameters.GetValueOrDefault("opaque");
        explicitAlgorithm = parameters.TryGetValue("algorithm", out var algorithm);
        if (explicitAlgorithm && !string.Equals(algorithm, "MD5", StringComparison.OrdinalIgnoreCase))
            throw InvalidChallenge();
        if (parameters.TryGetValue("qop", out var qop))
        {
            if (!qop.Split(',', StringSplitOptions.TrimEntries).Contains("auth", StringComparer.OrdinalIgnoreCase))
                throw InvalidChallenge();
            useQop = true;
        }

        ha1 = Hash($"bblp:{realm}:{accessCode}");
    }

    public string Authorization(string method, string uri)
    {
        var input = nonce;
        var options = opaque == null ? "" : $", opaque=\"{opaque}\"";
        // Legacy live555 rejects unquoted parameters when no algorithm was advertised.
        if (explicitAlgorithm) options += ", algorithm=MD5";
        if (useQop)
        {
            var nc = (++nonceCount).ToString("x8", CultureInfo.InvariantCulture);
            var cnonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            input += $":{nc}:{cnonce}:auth";
            options += $", qop=auth, nc={nc}, cnonce=\"{cnonce}\"";
        }

        var ha2 = Hash($"{method}:{uri}");
        var response = Hash($"{ha1}:{input}:{ha2}");
        return $"Authorization: Digest username=\"bblp\", realm=\"{realm}\", nonce=\"{nonce}\", "
            + $"uri=\"{uri}\", response=\"{response}\"{options}\r\n";
    }

    private static Dictionary<string, string> Parse(string challenge)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var quoted = false;
        var start = 0;
        for (var i = 0; i <= challenge.Length; i++)
        {
            if (i < challenge.Length && challenge[i] == '"')
                quoted = !quoted;
            if (i < challenge.Length && (quoted || challenge[i] != ','))
                continue;

            var field = challenge[start..i].Split('=', 2, StringSplitOptions.TrimEntries);
            if (field.Length != 2 || !parameters.TryAdd(field[0], ReadValue(field[1])))
                throw InvalidChallenge();
            start = i + 1;
        }
        return parameters;
    }

    private static string ReadValue(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];
        if (value.Length == 0 || value.Any(c => c is '"' or '\\' || char.IsControl(c)))
            throw InvalidChallenge();
        return value;
    }

    private static InvalidDataException InvalidChallenge() => new("打印机相机的认证方式不受支持，或认证请求无效。");

#pragma warning disable CA5351, S4790 // The printer's RTSP Digest challenge requires MD5 inside an authenticated TLS connection.
    private static string Hash(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
#pragma warning restore CA5351, S4790
}
