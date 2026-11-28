using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

public class OtherThreadBreakpointDuringStepTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string SourcePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "OtherThreadBreakpointDuringStepClass.cs");
	private const int StepsInitLine = 16;
	private const int WorkerHitLine = 32;

	[Fact]
	public async Task StepOver_RepeatedlyWhileAnotherThreadHitsABreakpoint_ReportsEveryHit()
	{
		var startSuspended = true;
		var (host, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = host;

		await host
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();

		host
			.WithBreakpointsRequest(SourcePath, [new SharpDbgBreakpointRequest(StepsInitLine)])
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().line.Should().Be(StepsInitLine);
		var steppingThreadId = stoppedEvent.ThreadId!.Value;
		host.WithBreakpointsRequest(SourcePath, [new SharpDbgBreakpointRequest(WorkerHitLine)]);

		List<int> workerHitsSeen = [];
		for (var step = 0; step < 600; step++)
		{
			host.WithStepOverRequest(steppingThreadId);
			stoppedEvent = await host.WaitForStoppedEvent();
			if (stoppedEvent.ThreadId == steppingThreadId)
			{
				stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
				continue;
			}
			stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Breakpoint);
			stoppedEvent.ReadStopInfo().line.Should().Be(WorkerHitLine);
			var frameId = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value).Id;
			workerHitsSeen.Add(int.Parse(host.Evaluate(frameId, "hit").Result));
		}

		// Each hit has the next count, so a hit that was not reported leaves a gap
		workerHitsSeen.Should().NotBeEmpty();
		workerHitsSeen.Should().Equal(Enumerable.Range(workerHitsSeen[0], workerHitsSeen.Count));
	}
}
