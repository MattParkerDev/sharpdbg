using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

public class OtherThreadBreakpointDuringStepTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string SourcePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "OtherThreadBreakpointDuringStepClass.cs");
	private const int StepsInitLine = 19;
	private const int WorkerHitLine = 36;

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

	// If the stepping thread runs during an evaluation on the worker, it can end up in runtime code, where the next step fails
	[Fact]
	public async Task StepOver_AfterAnEvaluationOnAnotherThread_SteppingThreadHasNotMoved()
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

		var evaluations = 0;
		for (var step = 0; step < 300; step++)
		{
			host.WithStepOverRequest(steppingThreadId);
			stoppedEvent = await host.WaitForStoppedEvent();
			if (stoppedEvent.ThreadId == steppingThreadId)
			{
				stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
				continue;
			}
			stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Breakpoint);
			var steppingFrameBefore = host.GetTopStackFrame(steppingThreadId);
			var frameId = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value).Id;
			var hit = host.Evaluate(frameId, "hit").Result;
			// Several times, to give the stepping thread time to move
			for (var i = 0; i < 5; i++) host.Evaluate(frameId, "hit.ToString()").Result.Should().Be($"\"{hit}\"");
			evaluations++;
			var steppingFrameAfter = host.GetTopStackFrame(steppingThreadId);
			(steppingFrameAfter.Name, steppingFrameAfter.Line, steppingFrameAfter.Column).Should().Be((steppingFrameBefore.Name, steppingFrameBefore.Line, steppingFrameBefore.Column));
		}

		evaluations.Should().BePositive();
	}

	// The test steps the main thread while a background thread (RunWorker) loops over a line with a breakpoint on it.
	// Sometimes both happen in the same stop: the step finishes and the background thread hits its breakpoint. The debugger should report
	// the breakpoint. The bug: it reports the step, then reports the breakpoint as soon as we step again, before the main thread has moved.
	// How the test spots it: the background thread can't be on the breakpoint line without having hit the breakpoint. So if a step stop
	// finds it newly on that line, and the very next stop is that breakpoint with the main thread still where it was, the hit was held back
	[Fact]
	public async Task StepOver_WhenABreakpointOnAnotherThreadIsQueuedBehindTheStepComplete_ReportsTheBreakpointInsteadOfTheStep()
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

		// The debuggee only reaches the first breakpoint once the worker is running
		var workerThreadId = host.SendRequestSync(new ThreadsArguments()).Threads.Single(t => t.Name == "OtherThreadBreakpointDuringStepWorker").Id;
		var workerWasOnHitLine = IsWorkerOnHitLine();
		List<int> lateReportSteps = [];
		(int Line, int Column)? pendingHitStepPosition = null;
		var stepStopsChecked = 0;
		for (var step = 0; step < 600; step++)
		{
			host.WithStepOverRequest(steppingThreadId);
			stoppedEvent = await host.WaitForStoppedEvent();
			var workerIsOnHitLine = IsWorkerOnHitLine();
			if (stoppedEvent.ThreadId == steppingThreadId)
			{
				stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
				stepStopsChecked++;
				pendingHitStepPosition = workerIsOnHitLine is true && workerWasOnHitLine is false ? Position(host.GetTopStackFrame(steppingThreadId)) : null;
			}
			else
			{
				stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Breakpoint);
				stoppedEvent.ReadStopInfo().line.Should().Be(WorkerHitLine);
				// The pending hit was reported on this resume, while the stepping thread is still where the step stopped
				if (pendingHitStepPosition is { } stepPosition && Position(host.GetTopStackFrame(steppingThreadId)) == stepPosition)
				{
					lateReportSteps.Add(step - 1);
					testOutputHelper.WriteLine($"Step {step - 1} was reported while the worker's breakpoint hit was pending; the hit was reported on the next resume, with the stepping thread still at {stepPosition}");
				}
				pendingHitStepPosition = null;
			}
			workerWasOnHitLine = workerIsOnHitLine;
		}

		stepStopsChecked.Should().BePositive();
		lateReportSteps.Should().BeEmpty("a breakpoint hit in the same stop as a step finishing should be reported instead of the step");
		return;

		static (int Line, int Column) Position(StackFrame frame) => (frame.Line, frame.Column);

		// Even inside RunWorker, the worker is sometimes stopped in runtime code with no managed frames to show.
		// Where it is is then unknown, so the next stop can't tell whether it has newly arrived on the line
		bool? IsWorkerOnHitLine() =>
			host.SendRequestSync(new StackTraceArguments { ThreadId = workerThreadId, StartFrame = 0, Levels = 1 }).StackFrames.SingleOrDefault() is { } frame ? frame.Line == WorkerHitLine : null;
	}
}
