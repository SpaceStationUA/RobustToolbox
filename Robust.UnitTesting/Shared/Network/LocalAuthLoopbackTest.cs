using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client;
using Robust.Shared;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Serialization;
using Robust.Shared.Player;

namespace Robust.UnitTesting.Shared.Network;

[TestFixture]
[NonParallelizable]
public sealed class LocalAuthLoopbackTest : RobustIntegrationTest
{
    private static readonly Guid TestUserId = Guid.Parse("6cbb3c85-1c6b-4b4f-8f0e-29e91e2a7d5c");
    private const string TestUserName = "LocalAuthUser";
    private const string TestToken = "test-launcher-token";
    private const string ValidSecret = "correct-horse-battery-staple";

    private string _oldPathOffset = string.Empty;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        // Robust.UnitTesting outputs to bin/Release/net10.0 instead of the repo's usual bin layout,
        // so point the engine resource lookup at the RobustToolbox root.
        _oldPathOffset = ProgramShared.PathOffset;
        ProgramShared.PathOffset = "../../";
    }

    [OneTimeTearDown]
    public void RestorePathOffset()
    {
        ProgramShared.PathOffset = _oldPathOffset;
    }

    [Test]
    public void ShouldUseLocalAuth_OnlyLoopback()
    {
        const string configured = "http://127.0.0.1:8787/internal/auth/";

        Assert.Multiple(() =>
        {
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.Loopback, configured), Is.True);
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.IPv6Loopback, configured), Is.True);
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.Parse("::ffff:127.0.0.1"), configured), Is.True);
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.Loopback, string.Empty), Is.False);
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.Loopback, "   "), Is.False);
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.Loopback, null), Is.False);
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.Parse("203.34.137.12"), configured), Is.False);
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.Parse("8.8.8.8"), configured), Is.False);
            Assert.That(NetManager.ShouldUseLocalAuth(IPAddress.IPv6Any, configured), Is.False);
        });
    }

    [Test]
    public void TryNormalizeLoopbackAuthUri_OnlyLoopbackAndStripsQueryFragment()
    {
        Assert.That(
            NetManager.TryNormalizeLoopbackAuthUri("http://127.0.0.1:8787/internal/auth", out var normalized),
            Is.True);
        Assert.That(normalized, Is.EqualTo("http://127.0.0.1:8787/internal/auth/"));

        Assert.That(
            NetManager.TryNormalizeLoopbackAuthUri("http://127.0.0.1:8787/internal/auth/?secret=leak#frag", out normalized),
            Is.True);
        Assert.That(normalized, Is.EqualTo("http://127.0.0.1:8787/internal/auth/"));
        Assert.That(normalized, Does.Not.Contain("?").And.Not.Contain("#"));

        Assert.That(
            NetManager.TryNormalizeLoopbackAuthUri("https://localhost:8443/auth", out normalized),
            Is.True);
        Assert.That(normalized, Is.EqualTo("https://localhost:8443/auth/"));

        Assert.That(
            NetManager.TryNormalizeLoopbackAuthUri("http://[::1]:8787/auth", out normalized),
            Is.True);
        Assert.That(normalized, Is.EqualTo("http://[::1]:8787/auth/"));

        Assert.That(NetManager.TryNormalizeLoopbackAuthUri("https://evil.example.com/auth/", out _), Is.False);
        Assert.That(NetManager.TryNormalizeLoopbackAuthUri("http://203.34.137.12/auth/", out _), Is.False);
        Assert.That(NetManager.TryNormalizeLoopbackAuthUri("http://127.0.0.1@evil.example.com/auth/", out _), Is.False);
        Assert.That(NetManager.TryNormalizeLoopbackAuthUri("ftp://127.0.0.1/auth/", out _), Is.False);
        Assert.That(NetManager.TryNormalizeLoopbackAuthUri("not a url", out _), Is.False);
        Assert.That(NetManager.TryNormalizeLoopbackAuthUri(string.Empty, out _), Is.False);
    }

    [Test]
    public async Task FullLoopbackHandshake_ValidSecretAuthenticatesWithRealUuid()
    {
        var secretFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(secretFile, ValidSecret + "\n");

        await using var mock = new MockLocalAuthServer(ValidSecret);

        var oldServer = Environment.GetEnvironmentVariable("ROBUST_AUTH_SERVER");
        var oldUserId = Environment.GetEnvironmentVariable("ROBUST_AUTH_USERID");
        var oldToken = Environment.GetEnvironmentVariable("ROBUST_AUTH_TOKEN");
        Environment.SetEnvironmentVariable("ROBUST_AUTH_SERVER", mock.AuthBaseUrl);
        Environment.SetEnvironmentVariable("ROBUST_AUTH_USERID", TestUserId.ToString());
        Environment.SetEnvironmentVariable("ROBUST_AUTH_TOKEN", TestToken);

        ServerIntegrationInstance? server = null;
        ClientIntegrationInstance? client = null;
        try
        {
            var port = GetFreeUdpPort();
            server = StartServer(CreateServerOptions(port, secretFile, mock.AuthBaseUrl));
            client = StartClient(CreateClientOptions());

            await Task.WhenAll(server.WaitIdleAsync(), client.WaitIdleAsync());

            var connected = new TaskCompletionSource<NetUserId>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await client.WaitPost(() =>
            {
                client.NetMan.Connected += (_, args) => connected.TrySetResult(args.Channel.UserId);
                ((IClientNetManager) client.NetMan).ConnectFailed += (_, args) => failed.TrySetResult(args.Reason);
            });

            await ConnectToServer(client, port);

            var session = await WaitForServerSession(server, client);
            Assert.That(session.AuthType, Is.EqualTo(LoginType.LoggedIn));
            Assert.That(session.UserId, Is.EqualTo(new NetUserId(TestUserId)));
            Assert.That(session.Name, Is.EqualTo(TestUserName));

            await WaitForCondition(server, client, () => connected.Task.IsCompleted || failed.Task.IsCompleted,
                "Client handshake did not complete.");
            if (failed.Task.IsCompleted)
            {
                var reason = await failed.Task;
                Assert.Fail($"Client connect failed: {reason}");
            }

            Assert.That(await connected.Task, Is.EqualTo(new NetUserId(TestUserId)));

            await WaitForCondition(server, client, () => client.NetMan.IsConnected, "client did not reach connected state");

            var hasJoined = mock.Requests.Where(r => r.Path == "/internal/auth/api/session/hasJoined").ToArray();
            Assert.That(hasJoined, Is.Not.Empty);
            Assert.That(hasJoined.All(r => r.SecretHeader == ValidSecret), Is.True);
            Assert.That(hasJoined.Last().Query, Does.Contain($"userId={TestUserId}"));
            Assert.That(hasJoined.Last().Query, Does.Contain("hash="));
            Assert.That(mock.Requests.Any(r => r.Path == "/internal/auth/api/session/join"), Is.True);
            Assert.That(mock.Requests.Any(r => r.Path == "/api/session/hasJoined"), Is.False,
                "Server must not hit auth.server when local auth is configured for loopback.");
        }
        finally
        {
            if (client != null)
                client.Stop();
            if (server != null)
                server.Stop();
            Environment.SetEnvironmentVariable("ROBUST_AUTH_SERVER", oldServer);
            Environment.SetEnvironmentVariable("ROBUST_AUTH_USERID", oldUserId);
            Environment.SetEnvironmentVariable("ROBUST_AUTH_TOKEN", oldToken);
            File.Delete(secretFile);
        }
    }

    [Test]
    public async Task FullLoopbackHandshake_WrongSecretFailsClosed()
    {
        var secretFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(secretFile, "wrong-secret\n");

        await using var mock = new MockLocalAuthServer(ValidSecret);

        var oldServer = Environment.GetEnvironmentVariable("ROBUST_AUTH_SERVER");
        var oldUserId = Environment.GetEnvironmentVariable("ROBUST_AUTH_USERID");
        var oldToken = Environment.GetEnvironmentVariable("ROBUST_AUTH_TOKEN");
        Environment.SetEnvironmentVariable("ROBUST_AUTH_SERVER", mock.AuthBaseUrl);
        Environment.SetEnvironmentVariable("ROBUST_AUTH_USERID", TestUserId.ToString());
        Environment.SetEnvironmentVariable("ROBUST_AUTH_TOKEN", TestToken);

        ServerIntegrationInstance? server = null;
        ClientIntegrationInstance? client = null;
        try
        {
            var port = GetFreeUdpPort();
            server = StartServer(CreateServerOptions(port, secretFile, mock.AuthBaseUrl));
            client = StartClient(CreateClientOptions());

            await Task.WhenAll(server.WaitIdleAsync(), client.WaitIdleAsync());

            var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await client.WaitPost(() => ((IClientNetManager) client.NetMan).ConnectFailed += (_, args) => failed.TrySetResult(args.Reason));

            await ConnectToServer(client, port);

            var requestTask = mock.WaitForRequest(r => r.Path == "/internal/auth/api/session/hasJoined", server, client);
            var finished = await Task.WhenAny(requestTask, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.That(finished, Is.SameAs(requestTask), "Server never contacted the local auth proxy.");

            var request = await requestTask;
            Assert.That(request.SecretHeader, Is.EqualTo("wrong-secret"));

            await WaitForCondition(server, client, () => failed.Task.IsCompleted, "Expected rejection of the wrong secret");
            await WaitForCondition(server, client, () => !client.NetMan.IsConnected,
                "client should not be connected after local auth failure", 200);

            // Give the server/client handshake a few clean ticks to settle and verify no session exists.
            await RunTicksSync(server, client, 10);
            Assert.That(server.PlayerMan.SessionsDict, Is.Empty);
            Assert.That(client.NetMan.IsConnected, Is.False);
        }
        finally
        {
            if (client != null)
                client.Stop();
            if (server != null)
                server.Stop();
            Environment.SetEnvironmentVariable("ROBUST_AUTH_SERVER", oldServer);
            Environment.SetEnvironmentVariable("ROBUST_AUTH_USERID", oldUserId);
            Environment.SetEnvironmentVariable("ROBUST_AUTH_TOKEN", oldToken);
            File.Delete(secretFile);
        }
    }

    [Test]
    public async Task FullLoopbackHandshake_InvalidHasJoinedFailsClosed()
    {
        var secretFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(secretFile, ValidSecret);

        await using var mock = new MockLocalAuthServer(ValidSecret) { ReturnInvalidHasJoined = true };

        var oldServer = Environment.GetEnvironmentVariable("ROBUST_AUTH_SERVER");
        var oldUserId = Environment.GetEnvironmentVariable("ROBUST_AUTH_USERID");
        var oldToken = Environment.GetEnvironmentVariable("ROBUST_AUTH_TOKEN");
        Environment.SetEnvironmentVariable("ROBUST_AUTH_SERVER", mock.AuthBaseUrl);
        Environment.SetEnvironmentVariable("ROBUST_AUTH_USERID", TestUserId.ToString());
        Environment.SetEnvironmentVariable("ROBUST_AUTH_TOKEN", TestToken);

        ServerIntegrationInstance? server = null;
        ClientIntegrationInstance? client = null;
        try
        {
            var port = GetFreeUdpPort();
            server = StartServer(CreateServerOptions(port, secretFile, mock.AuthBaseUrl));
            client = StartClient(CreateClientOptions());

            await Task.WhenAll(server.WaitIdleAsync(), client.WaitIdleAsync());

            var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await client.WaitPost(() => ((IClientNetManager) client.NetMan).ConnectFailed += (_, args) => failed.TrySetResult(args.Reason));
            await ConnectToServer(client, port);

            var requestTask = mock.WaitForRequest(r => r.Path == "/internal/auth/api/session/hasJoined", server, client);
            var finished = await Task.WhenAny(requestTask, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.That(finished, Is.SameAs(requestTask), "Server never contacted the local auth proxy.");

            await requestTask;
            await WaitForCondition(server, client, () => failed.Task.IsCompleted, "Expected rejection of invalid hasJoined");
            await WaitForCondition(server, client, () => !client.NetMan.IsConnected,
                "client should not be connected after invalid hasJoined response", 200);

            await RunTicksSync(server, client, 10);
            Assert.That(server.PlayerMan.SessionsDict, Is.Empty);
            Assert.That(client.NetMan.IsConnected, Is.False);
        }
        finally
        {
            if (client != null)
                client.Stop();
            if (server != null)
                server.Stop();
            Environment.SetEnvironmentVariable("ROBUST_AUTH_SERVER", oldServer);
            Environment.SetEnvironmentVariable("ROBUST_AUTH_USERID", oldUserId);
            Environment.SetEnvironmentVariable("ROBUST_AUTH_TOKEN", oldToken);
            File.Delete(secretFile);
        }
    }

    private static Task ConnectToServer(ClientIntegrationInstance client, int port)
    {
        // Pirate: the real client must enter Connecting before it can receive ConnectFailed.
        var baseClient = client.ResolveDependency<IBaseClient>();
        return client.WaitPost(() => baseClient.ConnectToServer(new DnsEndPoint("127.0.0.1", port)));
    }

    private static ServerIntegrationOptions CreateServerOptions(int port, string secretFile, string mockBaseUrl)
    {
        var options = new ServerIntegrationOptions
        {
            Pool = false,
            FailureLogLevel = LogLevel.Fatal,
            InitIoC = () =>
            {
                IoCManager.Register<INetManager, NetManager>(overwrite: true);
                IoCManager.Register<IServerNetManager, NetManager>(overwrite: true);
                IoCManager.Register<IRobustMappedStringSerializer, RobustMappedStringSerializer>(overwrite: true);
            },
        };

        options.CVarOverrides[CVars.NetPort.Name] = port.ToString();
        options.CVarOverrides[CVars.NetBindTo.Name] = "127.0.0.1";
        options.CVarOverrides[CVars.NetDualStack.Name] = "false";
        options.CVarOverrides[CVars.NetHWId.Name] = "false"; // Pirate: the mock login must not read or create a runner HWID.
        options.CVarOverrides[CVars.AuthMode.Name] = ((int) AuthMode.Required).ToString();
        options.CVarOverrides[CVars.AuthAllowLocal.Name] = "true";
        options.CVarOverrides[CVars.AuthServer.Name] = "http://127.0.0.1:1/";
        options.CVarOverrides[CVars.AuthLocalAuthServer.Name] = mockBaseUrl;
        options.CVarOverrides[CVars.AuthLocalAuthSecretFile.Name] = secretFile;
        return options;
    }

    private static ClientIntegrationOptions CreateClientOptions()
    {
        return new ClientIntegrationOptions
        {
            Pool = false,
            FailureLogLevel = LogLevel.Fatal,
            InitIoC = () =>
            {
                IoCManager.Register<INetManager, NetManager>(overwrite: true);
                IoCManager.Register<IClientNetManager, NetManager>(overwrite: true);
                IoCManager.Register<IRobustMappedStringSerializer, RobustMappedStringSerializer>(overwrite: true);
            },
        };
    }

    private static int GetFreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint) udp.Client.LocalEndPoint!).Port;
    }

    private static async Task<ICommonSession> WaitForServerSession(
        ServerIntegrationInstance server,
        ClientIntegrationInstance client)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(15))
        {
            await TickPair(server, client);
            if (server.PlayerMan.TryGetSessionById(new NetUserId(TestUserId), out var session))
                return session;
            await Task.Delay(25);
        }

        Assert.Fail("Timed out waiting for the authenticated server session.");
        throw new InvalidOperationException();
    }

    private static async Task WaitForCondition(
        ServerIntegrationInstance server,
        ClientIntegrationInstance client,
        Func<bool> condition,
        string message,
        int maxAttempts = 400)
    {
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < maxAttempts; i++)
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(15))
                break;
            await TickPair(server, client);
            if (condition())
                return;
            await Task.Delay(25);
        }

        Assert.Fail(message);
    }

    private static async Task TickPair(ServerIntegrationInstance server, ClientIntegrationInstance client)
    {
        await server.WaitRunTicks(1);
        await client.WaitRunTicks(1);
    }

    private sealed record RecordedRequest(string Method, string Path, string Query, string? SecretHeader);

    private sealed class MockLocalAuthServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private readonly string _expectedSecret;

        public string BaseUrl { get; }
        public string AuthBaseUrl => BaseUrl + "internal/auth/";
        public bool ReturnInvalidHasJoined { get; set; }
        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        public MockLocalAuthServer(string expectedSecret)
        {
            _expectedSecret = expectedSecret;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint) _listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}/";
            _acceptTask = Task.Run(AcceptLoop);
        }

        public async Task<RecordedRequest> WaitForRequest(
            Func<RecordedRequest, bool> predicate,
            ServerIntegrationInstance server,
            ClientIntegrationInstance client)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(15))
            {
                foreach (var request in Requests)
                {
                    if (predicate(request))
                        return request;
                }

                await TickPair(server, client);
                await Task.Delay(25);
            }

            throw new TimeoutException("Timed out waiting for mock auth request.");
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }

                _ = Task.Run(() => HandleClient(client), _cts.Token);
            }
        }

        private async Task HandleClient(TcpClient client)
        {
            try
            {
                using var _ = client;
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false,
                    bufferSize: 4096, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(_cts.Token);
                if (string.IsNullOrEmpty(requestLine))
                    return;

                var parts = requestLine.Split(' ');
                if (parts.Length < 2)
                    return;

                var method = parts[0];
                var target = parts[1];
                var queryIndex = target.IndexOf('?');
                var path = queryIndex < 0 ? target : target[..queryIndex];
                var query = queryIndex < 0 ? string.Empty : target[(queryIndex + 1)..];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_cts.Token)))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0)
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }

                // JsonContent can stream the join request. Drain it before closing the mock socket.
                if (headers.TryGetValue("Transfer-Encoding", out var encoding) &&
                    encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    while (await reader.ReadLineAsync(_cts.Token) is { } size)
                    {
                        var length = Convert.ToInt32(size, 16);
                        if (length > 0)
                            await reader.ReadBlockAsync(new char[length].AsMemory(), _cts.Token);
                        await reader.ReadLineAsync(_cts.Token);
                        if (length == 0)
                            break;
                    }
                }
                else if (headers.TryGetValue("Content-Length", out var lengthRaw) &&
                         int.TryParse(lengthRaw, out var contentLength) && contentLength > 0)
                {
                    await reader.ReadBlockAsync(new char[contentLength].AsMemory(), _cts.Token);
                }

                headers.TryGetValue("X-Local-Auth-Secret", out var secretHeader);
                Requests.Enqueue(new RecordedRequest(method, path, query, secretHeader));

                if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                    path.Equals("/internal/auth/api/session/join", StringComparison.Ordinal))
                {
                    await WriteResponse(stream, 200, "OK", "application/json", "{}");
                    return;
                }

                if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                    path.Equals("/internal/auth/api/session/hasJoined", StringComparison.Ordinal))
                {
                    if (!string.Equals(secretHeader, _expectedSecret, StringComparison.Ordinal))
                    {
                        await WriteResponse(stream, 401, "Unauthorized", "application/json", "{}");
                        return;
                    }

                    if (ReturnInvalidHasJoined)
                    {
                        await WriteResponse(stream, 200, "OK", "application/json", "{\"isValid\":false}");
                        return;
                    }

                    var response = JsonSerializer.Serialize(new
                    {
                        isValid = true,
                        userData = new
                        {
                            userName = TestUserName,
                            userId = TestUserId,
                            patronTier = (string?) null,
                            createdTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                        },
                        connectionData = new
                        {
                            hwids = Array.Empty<string>(),
                            trust = 0.5f,
                        },
                    });
                    await WriteResponse(stream, 200, "OK", "application/json", response);
                    return;
                }

                await WriteResponse(stream, 404, "Not Found", "text/plain", "Not found");
            }
            catch (Exception)
            {
                // Best-effort mock server: ignore malformed or cancelled connections.
            }
        }

        private static async Task WriteResponse(
            NetworkStream stream,
            int statusCode,
            string reason,
            string contentType,
            string body)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            var header = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                         $"Content-Type: {contentType}\r\n" +
                         $"Content-Length: {bodyBytes.Length}\r\n" +
                         "Connection: close\r\n\r\n";
            var headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes);
            await stream.WriteAsync(bodyBytes);
            await stream.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptTask;
            }
            catch
            {
                // ignored
            }

            _cts.Dispose();
        }
    }
}
