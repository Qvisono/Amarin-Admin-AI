using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Два конца настоящего WebSocket общаются в памяти. Проверяем и запрос на переключение
/// протокола, и порядок двоичных кадров, не открывая порты и не предъявляя реальный ключ.
/// </summary>
internal sealed class RealtimeSocketHandler : HttpMessageHandler
{
    private readonly Channel<byte[]> _toServer = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _toClient = Channel.CreateUnbounded<byte[]>();
    internal WebSocket Server { get; }
    internal HttpRequestMessage? Request { get; private set; }
    internal HttpStatusCode Status { get; init; } = HttpStatusCode.SwitchingProtocols;

    internal RealtimeSocketHandler() =>
        Server = WebSocket.CreateFromStream(new Link(_toServer, _toClient), true, "openrouter-events", Timeout.InfiniteTimeSpan);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Request = request;
        var response = new HttpResponseMessage(Status);
        if (Status == HttpStatusCode.SwitchingProtocols)
        {
            var nonce = request.Headers.GetValues("Sec-WebSocket-Key").Single();
            var accept = SHA1.HashData(Encoding.ASCII.GetBytes(nonce + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
            response.Headers.Add("Connection", "Upgrade");
            response.Headers.Add("Upgrade", "websocket");
            response.Headers.Add("Sec-WebSocket-Accept", Convert.ToBase64String(accept));
            response.Headers.Add("Sec-WebSocket-Protocol", "openrouter-events");
            response.Content = new Upgrade(new Link(_toClient, _toServer));
        }

        return Task.FromResult(response);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Server.Dispose();
        }

        base.Dispose(disposing);
    }

    internal async Task<byte[]> ReadAsync(WebSocketMessageType type, CancellationToken token)
    {
        var buffer = new byte[8192];
        var message = await Server.ReceiveAsync(buffer.AsMemory(), token);
        Assert.Equal(type, message.MessageType);
        Assert.True(message.EndOfMessage);
        return buffer[..message.Count];
    }

    internal async Task<string> ReadTextAsync(CancellationToken token) =>
        Encoding.UTF8.GetString(await ReadAsync(WebSocketMessageType.Text, token));

    internal ValueTask WriteAsync(string json, CancellationToken token, bool end = true) =>
        Server.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, end, token);

    private sealed class Upgrade(Stream stream) : HttpContent
    {
        protected override Stream CreateContentReadStream(CancellationToken cancellationToken) => stream;
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class Link(Channel<byte[]> input, Channel<byte[]> output) : Stream
    {
        private ReadOnlyMemory<byte> _remaining;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining.IsEmpty)
            {
                _remaining = await input.Reader.ReadAsync(cancellationToken);
            }

            var count = Math.Min(buffer.Length, _remaining.Length);
            _remaining[..count].CopyTo(buffer);
            _remaining = _remaining[count..];
            return count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            output.Writer.WriteAsync(buffer.ToArray(), cancellationToken);
    }
}
