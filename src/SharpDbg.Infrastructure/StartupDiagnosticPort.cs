using Microsoft.Diagnostics.NETCore.Client;

namespace SharpDbg.Infrastructure;

/// <summary>
/// A diagnostic port that a debuggee started by the client (runInTerminal) connects to as its runtime starts, and waits on until it is
/// resumed (DOTNET_DiagnosticPorts, connect mode, suspended). The runtime says which process it is when it connects, so the debugger does
/// not depend on the client knowing the process id: VS Code answers runInTerminal with the terminal shell's id at most, never the
/// debuggee's (https://github.com/microsoft/vscode/issues/61640).
/// </summary>
public sealed class StartupDiagnosticPort : IAsyncDisposable
{
	private readonly ReversedDiagnosticsServer _server;

	private StartupDiagnosticPort(string address)
	{
		Address = address;
		_server = new ReversedDiagnosticsServer(address);
		_server.Start();
	}

	/// <summary>A named pipe on Windows, a Unix domain socket in the temp folder elsewhere</summary>
	public string Address { get; }

	/// <summary>What to add to the debuggee's DOTNET_DiagnosticPorts: connect to <see cref="Address"/>, then wait to be resumed</summary>
	public string DiagnosticPortsEntry => $"{Address},connect,suspend";

	public static StartupDiagnosticPort Create()
	{
		var name = $"sharpdbg-{Environment.ProcessId}-{Guid.NewGuid():N}"[..40];
		// a socket path is limited to 104 bytes on macOS, whose temp folder is already long
		return new StartupDiagnosticPort(OperatingSystem.IsWindows() ? name : Path.Combine(Path.GetTempPath(), $"{name}.sock"));
	}

	/// <summary>Adds this port to the debuggee's environment, after any diagnostic ports it already has</summary>
	public void AddTo(Dictionary<string, string> environment)
	{
		environment["DOTNET_DiagnosticPorts"] = environment.TryGetValue("DOTNET_DiagnosticPorts", out var ports) && string.IsNullOrWhiteSpace(ports) is false
			? $"{ports};{DiagnosticPortsEntry}"
			: DiagnosticPortsEntry;
	}

	/// <summary>Waits until the debuggee's runtime has connected; it stays suspended until <see cref="ResumeRuntime"/></summary>
	public async Task<StartedRuntime> WaitForRuntime(TimeSpan timeout)
	{
		using var cts = new CancellationTokenSource(timeout);
		try
		{
			var info = await _server.AcceptAsync(cts.Token);
			return new StartedRuntime(info.ProcessId, info.Endpoint);
		}
		catch (OperationCanceledException) when (cts.IsCancellationRequested)
		{
			throw new TimeoutException($"The program started in the terminal did not connect to the debugger within {timeout.TotalSeconds:0} s ({Address})");
		}
	}

	public async ValueTask DisposeAsync() => await _server.DisposeAsync();

	public sealed class StartedRuntime(int processId, IpcEndpoint endpoint)
	{
		public int ProcessId { get; } = processId;

		public void ResumeRuntime() => new DiagnosticsClient(endpoint).ResumeRuntime();
	}
}
