using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace SharpDbg.Cli.Tests.Helpers;

/// <summary>A server on 127.0.0.1 for symbol and source downloads: answers from a table of paths, and records each request</summary>
public sealed class LocalHttpServer : IDisposable
{
	private readonly HttpListener _listener = new();
	private readonly Func<HttpListenerRequest, (int Status, byte[]? Body)> _respond;
	public ConcurrentQueue<(string Path, string? SymbolChecksum)> Requests { get; } = new();
	public string Url { get; }

	public LocalHttpServer(Func<HttpListenerRequest, (int Status, byte[]? Body)> respond)
	{
		_respond = respond;
		var port = FreePort();
		Url = $"http://127.0.0.1:{port}";
		_listener.Prefixes.Add(Url + "/");
		_listener.Start();
		_ = Task.Run(Serve);
	}

	public static int FreePort()
	{
		using var probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		return ((IPEndPoint)probe.LocalEndpoint).Port;
	}

	private async Task Serve()
	{
		while (_listener.IsListening)
		{
			HttpListenerContext context;
			try { context = await _listener.GetContextAsync(); }
			catch { return; }
			Requests.Enqueue((context.Request.Url!.AbsolutePath, context.Request.Headers["SymbolChecksum"]));
			var (status, body) = _respond(context.Request);
			context.Response.StatusCode = status;
			if (body is not null) await context.Response.OutputStream.WriteAsync(body);
			context.Response.Close();
		}
	}

	public void Dispose() => _listener.Close();
}

/// <summary>Accepts connections and never answers, as a symbol server that hangs</summary>
public sealed class SilentServer : IDisposable
{
	private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
	private readonly List<TcpClient> _clients = [];
	public string Url { get; }

	public SilentServer()
	{
		_listener.Start();
		Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
		_ = Task.Run(async () =>
		{
			while (true)
			{
				TcpClient client;
				try { client = await _listener.AcceptTcpClientAsync(); }
				catch { return; }
				lock (_clients) _clients.Add(client);
			}
		});
	}

	public void Dispose()
	{
		_listener.Stop();
		lock (_clients) foreach (var client in _clients) client.Dispose();
	}
}
