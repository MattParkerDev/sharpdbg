using System.Diagnostics;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests.Helpers;

/// <summary>
/// Answers runInTerminal as VS Code does: it runs the command in a terminal's shell and reports only that shell's process id
/// (https://github.com/microsoft/vscode/issues/61640). The program is a child of the shell, so the reported id is not the debuggee's.
/// With <paramref name="answerWhenTheTerminalCloses"/> it answers only once the shell has ended, as VS Code does for an external terminal on
/// Linux (it waits for the terminal program to exit).
/// </summary>
public sealed class VsCodeTerminal(bool answerWhenTheTerminalCloses = false) : IDapRequestHandler, IDisposable
{
	private readonly List<Process> _shells = [];

	public ValueTask<DapResponse> HandleRequestAsync(IDapRequest request, DapRequestContext context)
	{
		if (request is not RunInTerminalArguments arguments) return DapResponse.NotSupported(request);
		var process = Start(arguments);
		if (answerWhenTheTerminalCloses is false) return ValueTask.FromResult(DapResponse.Success(new RunInTerminalResponse { ShellProcessId = process.Id }));
		return new ValueTask<DapResponse>(process.WaitForExitAsync().ContinueWith(_ => DapResponse.Success(new RunInTerminalResponse())));
	}

	private Process Start(RunInTerminalArguments arguments)
	{
		var command = string.Join(' ', arguments.Args.Select(Quote));
		var shell = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
		{
			WorkingDirectory = arguments.Cwd,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};
		// not exec: the shell stays the parent of the program, as the interactive shell of a terminal does
		foreach (var argument in OperatingSystem.IsWindows() ? ["/c", command] : new[] { "-c", $"{command}; true" }) shell.ArgumentList.Add(argument);
		foreach (var (key, value) in arguments.Env ?? new Dictionary<string, string?>())
		{
			if (value is null) shell.Environment.Remove(key); else shell.Environment[key] = value;
		}
		var process = Process.Start(shell)!;
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		_shells.Add(process);
		return process;
	}

	private static string Quote(string argument) => OperatingSystem.IsWindows() ? $"\"{argument}\"" : $"'{argument.Replace("'", "'\\''")}'";

	public void Dispose()
	{
		foreach (var shell in _shells)
		{
			try { shell.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
			shell.Dispose();
		}
	}
}
