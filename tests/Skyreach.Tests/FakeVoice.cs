using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Skyreach.Tests;

internal static class FakeVoice
{
    internal sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public readonly List<(string Path, string Headers, string Body)> Requests = [];
        public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        /// <summary>A voice server on this PC. <paramref name="answer"/> gets the path, the body and the stream, and writes the response.</summary>
        public Server(Func<string, string, NetworkStream, Task> answer)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            var head = new List<byte>();
                            while (head.Count < 4 || head[^4] != '\r' || head[^3] != '\n' || head[^2] != '\r' || head[^1] != '\n')
                            {
                                var next = stream.ReadByte();
                                if (next < 0) return;
                                head.Add((byte)next);
                            }
                            var headers = Encoding.ASCII.GetString(head.ToArray());
                            var length = headers.Split("\r\n").Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Select(l => int.Parse(l[15..])).FirstOrDefault();
                            var body = new byte[length];
                            await stream.ReadExactlyAsync(body);
                            var (path, text) = (headers.Split(' ')[1], Encoding.UTF8.GetString(body));
                            lock (Requests) Requests.Add((path, headers, text));
                            await answer(path, text, stream);
                        }
                    });
                }
            });
        }

        public void Dispose() => _listener.Dispose();
    }

    internal static async Task SendAsync(Stream stream, string status, string type, byte[] body, string more = "")
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Type: {type}\r\n{more}Content-Length: {body.Length}\r\n\r\n"));
        await stream.WriteAsync(body);
    }
}
