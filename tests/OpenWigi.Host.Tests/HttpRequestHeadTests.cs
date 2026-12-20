using OpenWigi.Host.Remote;

namespace OpenWigi.Host.Tests;

public class HttpRequestHeadTests
{
    [Fact]
    public void Le_caminho_consulta_e_cabecalhos()
    {
        var head = HttpRequestHead.Parse(
            "GET /ws?t=abc%2B1&w=1280&h=400 HTTP/1.1\r\nHost: 192.168.0.10:47800\r\nUpgrade: websocket\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n")!;

        Assert.Equal(("GET", "/ws"), (head.Method, head.Path));
        Assert.Equal("abc+1", head.QueryValue("t"));
        Assert.Equal("1280", head.QueryValue("W"));
        Assert.True(head.IsWebSocket);
        Assert.Equal("192.168.0.10:47800", head.Headers["host"]);
    }

    [Fact]
    public void Pedido_sem_websocket_e_pagina_comum()
    {
        var head = HttpRequestHead.Parse("GET / HTTP/1.1\r\nHost: pc\r\n\r\n")!;

        Assert.Equal("/", head.Path);
        Assert.False(head.IsWebSocket);
        Assert.Null(head.QueryValue("t"));
    }

    [Fact]
    public void Texto_que_nao_e_http_da_null()
    {
        Assert.Null(HttpRequestHead.Parse("oi\r\n\r\n"));
        Assert.Null(HttpRequestHead.Parse("GET /\r\n\r\n"));
    }

    [Fact]
    public void Chave_do_websocket_segue_a_RFC()
    {
        // Exemplo da RFC 6455, seção 1.3.
        Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", HttpRequestHead.AcceptKey("dGhlIHNhbXBsZSBub25jZQ=="));
    }

    [Fact]
    public async Task Le_do_fluxo_sem_passar_da_linha_em_branco()
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes("GET /x HTTP/1.1\r\nA: b\r\n\r\nRESTO");
        using var stream = new MemoryStream(bytes);

        var head = await HttpRequestHead.ReadAsync(stream, default);

        Assert.Equal("/x", head!.Path);
        Assert.Equal((byte)'R', (byte)stream.ReadByte());
    }
}
