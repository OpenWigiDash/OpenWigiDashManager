using System.Security.Cryptography;
using System.Text;

namespace OpenWigi.Host.Remote;

/// <summary>
/// O começo de um pedido HTTP/1.1 (linha do pedido e cabeçalhos), o bastante para o servidor dos dispositivos na rede:
/// servir a página e aceitar o WebSocket. Sem corpo: só GET.
/// </summary>
public sealed record HttpRequestHead(string Method, string Path, IReadOnlyDictionary<string, string> Query,
    IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>Tamanho máximo do cabeçalho aceito.</summary>
    public const int MaxBytes = 8 * 1024;

    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    /// <summary>Pede para virar WebSocket (com a chave do cliente)?</summary>
    public bool IsWebSocket =>
        Headers.TryGetValue("upgrade", out var upgrade) && upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase)
        && Headers.ContainsKey("sec-websocket-key");

    public string? QueryValue(string name) => Query.GetValueOrDefault(name);

    /// <summary>Lê o texto até a linha em branco. null = não é um pedido HTTP que dê para entender.</summary>
    public static HttpRequestHead? Parse(string text)
    {
        var lines = text.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            return null;
        var target = first[1];
        var question = target.IndexOf('?');
        var path = Uri.UnescapeDataString(question < 0 ? target : target[..question]);
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (question >= 0)
            foreach (var pair in target[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = pair.IndexOf('=');
                var key = Uri.UnescapeDataString((equals < 0 ? pair : pair[..equals]).Replace('+', ' '));
                var value = equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' '));
                query.TryAdd(key, value);
            }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0)
                break;
            var colon = line.IndexOf(':');
            if (colon > 0)
                headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim());
        }
        return new HttpRequestHead(first[0], path, query, headers);
    }

    /// <summary>Lê o cabeçalho de <paramref name="stream"/> até a linha em branco (no máximo <see cref="MaxBytes"/>).</summary>
    public static async Task<HttpRequestHead?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            // Um byte por vez: o que vem depois da linha em branco já é do WebSocket e não pode ser consumido aqui.
            var read = await stream.ReadAsync(buffer.AsMemory(length, 1), cancellationToken);
            if (read == 0)
                return null;
            length++;
            if (length >= 4 && buffer[length - 4] == '\r' && buffer[length - 3] == '\n' && buffer[length - 2] == '\r' && buffer[length - 1] == '\n')
                return Parse(Encoding.ASCII.GetString(buffer, 0, length));
        }
        return null;
    }

    /// <summary>O <c>Sec-WebSocket-Accept</c> da resposta para a chave do cliente (RFC 6455).</summary>
    public static string AcceptKey(string clientKey) =>
        Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(clientKey.Trim() + WebSocketGuid)));
}
