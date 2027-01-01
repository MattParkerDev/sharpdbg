using System.Runtime.CompilerServices;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public static partial class TestHelper
{
	/// <summary>
	/// Launches the debuggee, with Edit and Continue unless <paramref name="hotReload"/> is false, optionally with a breakpoint, and lets it run
	/// </summary>
	public static async Task<(DebugProtocolHost Host, IDisposable Adapter)> LaunchHotReload(ITestOutputHelper testOutputHelper, HotReloadDebuggee debuggee, bool hotReload = true, int? breakpointLine = null)
	{
		var (host, adapter) = GetLaunchDebugProtocolHostInProc(testOutputHelper);
		var launch = DebugAdapterProcessHelper.GetLaunchRequest(debuggee.ProgramPath, stopAtEntry: false);
		launch.AdditionalProperties!["hotReload"] = hotReload;
		host.WithInitializeRequest().SendRequestSync(launch);
		await host.WaitForInitializedEvent();
		if (breakpointLine is { } line) host.WithBreakpointsRequest(line, debuggee.SourcePath);
		host.WithConfigurationDoneRequest();
		return (host, adapter);
	}

	public static ApplyDeltasArguments ApplyDeltasRequest(HotReloadDebuggee debuggee, HotReloadDelta deltas, IReadOnlyList<DocumentLineUpdates>? sequencePoints = null) => new()
	{
		Updates = [new ModuleUpdate { ModuleId = debuggee.ModuleId, MetadataDelta = deltas.MetadataDelta, IlDelta = deltas.IlDelta, PdbDelta = deltas.PdbDelta, SequencePoints = sequencePoints }]
	};

	public static DebugProtocolHost WithApplyDeltasRequest(this DebugProtocolHost debugProtocolHost, HotReloadDebuggee debuggee, HotReloadDelta deltas, IReadOnlyList<DocumentLineUpdates>? sequencePoints = null)
	{
		debugProtocolHost.SendRequestSync(ApplyDeltasRequest(debuggee, deltas, sequencePoints));
		return debugProtocolHost;
	}

	// The lines of the debuggee's output that a wait has read, per session
	private static readonly ConditionalWeakTable<DebugProtocolHost, StrongBox<int>> OutputLinesRead = new();

	/// <summary>
	/// The debuggee's next line of output, after the ones read before, that starts with one of <paramref name="prefixes"/>.
	/// Lines are read from all of its output so far, as one output event can carry several lines or part of one
	/// </summary>
	public static async Task<string> WaitForOutput(this DebugProtocolHost debugProtocolHost, params string[] prefixes)
	{
		var linesRead = OutputLinesRead.GetOrCreateValue(debugProtocolHost);
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
		while (true)
		{
			var output = string.Concat(debugProtocolHost.ReceivedEvents.OfType<OutputEvent>().Where(e => e.Category == OutputEvent.CategoryValue.Stdout).Select(e => e.Output));
			var lines = output.Split('\n');
			// The last line is not complete yet
			for (var index = linesRead.Value; index < lines.Length - 1; index++)
			{
				linesRead.Value = index + 1;
				if (prefixes.Any(lines[index].StartsWith)) return lines[index].TrimEnd('\r');
			}
			if (DateTime.UtcNow > deadline) throw new TimeoutException($"No line of output started with {string.Join(" or ", prefixes)}. The output was: {output}");
			await Task.Delay(20, TestContext.Current.CancellationToken);
		}
	}
}
