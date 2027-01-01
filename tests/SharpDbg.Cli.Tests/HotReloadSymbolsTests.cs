using AwesomeAssertions;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

// After applyDeltas: breakpoints, stack frames, steps and locals use the PDB of the method version that runs, and the lines the update moved
public class HotReloadSymbolsTests(ITestOutputHelper testOutputHelper)
{
	private const string Source = """
		using System;
		using System.Threading;

		static class Program
		{
			static void Main()
			{
				for (var i = 0; ; i++)
				{
					Console.WriteLine(Greeter.Greeting(i)); // loop
					Console.WriteLine(Greeter.Farewell(i));
					Thread.Sleep(20);
				}
			}
		}

		static class Greeter
		{
			public static string Greeting(int i)
			{
				return "old " + i; // greeting
			}

			public static string Farewell(int i)
			{
				return "bye " + i; // farewell
			}
		}
		""";

	// Greeting gets a line, which moves Farewell one line down without compiling it again
	private static readonly string SourceWithAddedLine = Source.Replace("""
				return "old " + i; // greeting
		""", """
				var doubled = i * 2; // added
				return "new " + doubled; // greeting
		""");

	[Fact]
	public async Task SetBreakpoints_OnALineTheUpdateAdded_StopsThere_AndStepsThroughTheNewCode()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForOutput("old ");

		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(SourceWithAddedLine, "Greeter.Greeting"));
		var addedLine = debuggee.LineOf("// added");
		host.WithBreakpointsRequest(debuggee.SourcePath, [new SharpDbgBreakpointRequest(addedLine)], out var response);

		response.Breakpoints.Single().Verified.Should().BeTrue(response.Breakpoints.Single().Message);
		response.Breakpoints.Single().Line.Should().Be(addedLine);
		var stoppedEvent = await host.WaitForStoppedEvent();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Source!.Path.Should().Be(debuggee.SourcePath);
		topFrame.Line.Should().Be(addedLine);
		host
			.WithScopesRequest(topFrame.Id, out var scopes)
			.WithVariablesRequest(scopes.Scopes.First().VariablesReference, out var locals);
		locals.Select(variable => variable.Name).Should().Contain("doubled");

		var (_, step) = await host.SendRequestAndWaitForStop(new NextArguments { ThreadId = stoppedEvent.ThreadId!.Value });
		step.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		host.GetTopStackFrame(step.ThreadId!.Value).Line.Should().Be(debuggee.LineOf("// greeting"));
	}

	[Fact]
	public async Task Breakpoint_InAMethodTheUpdateCompiledAgain_StopsInTheNewCode()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var greetingLine = debuggee.LineOf("// greeting");
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee, breakpointLine: greetingLine);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForStoppedEvent();

		// The added line is where the breakpoint's line now is
		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(SourceWithAddedLine, "Greeter.Greeting"));
		debuggee.LineOf("// added").Should().Be(greetingLine);
		host.WithContinueRequest();

		// The call it was stopped in finishes with the old code, the next one stops in the new code, which has the local
		var stoppedEvent = await host.WaitForStoppedEvent();
		(await host.WaitForOutput("old ", "new ")).Should().Be("old 0");
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Line.Should().Be(greetingLine);
		host
			.WithScopesRequest(topFrame.Id, out var scopes)
			.WithVariablesRequest(scopes.Scopes.First().VariablesReference, out var locals);
		locals.Select(variable => variable.Name).Should().Contain("doubled");
	}

	[Fact]
	public async Task StackTrace_OfACallOfTheOldVersion_ShowsItsOldLines()
	{
		// The update removes a line from Greeting, so the old and the new code have different lines at the same IL offset
		using var debuggee = new HotReloadDebuggee(SourceWithAddedLine);
		var greetingLine = debuggee.LineOf("// greeting");
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee, breakpointLine: greetingLine);
		using var _ = adapter;
		using var __ = host;
		var stoppedEvent = await host.WaitForStoppedEvent();

		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(Source.Replace("\"old \"", "\"new \""), "Greeter.Greeting"));

		host.GetTopStackFrame(stoppedEvent.ThreadId!.Value).Line.Should().Be(greetingLine);
		host.WithClearBreakpointsRequest(debuggee.SourcePath).WithContinueRequest();
		(await host.WaitForOutput("new ")).Should().Be("new 0");
		(await host.WaitForOutput("new ")).Should().Be("new 1");
	}

	[Fact]
	public async Task SetBreakpoints_InAMethodTheUpdateMovedWithoutCompilingIt_BindsWhereItsCodeIsNow()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var farewellStart = debuggee.LineOf("public static string Farewell");
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForOutput("bye ");

		// As Roslyn's EnC service gives them: from Farewell on (0-based), the code is one line further down
		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(SourceWithAddedLine, "Greeter.Greeting"),
			[new DocumentLineUpdates { FileName = debuggee.SourcePath, LineUpdates = [new LineUpdate { OldLine = farewellStart - 1, NewLine = farewellStart }] }]);
		var farewellLine = debuggee.LineOf("// farewell");
		var farewellColumn = File.ReadAllLines(debuggee.SourcePath)[farewellLine - 1].IndexOf("return", StringComparison.Ordinal) + 1;
		host.WithBreakpointsRequest(debuggee.SourcePath, [new SharpDbgBreakpointRequest(farewellLine)], out var response);

		response.Breakpoints.Single().Line.Should().Be(farewellLine);
		response.Breakpoints.Single().Column.Should().Be(farewellColumn);
		var stoppedEvent = await host.WaitForStoppedEvent();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Farewell");
		topFrame.Line.Should().Be(farewellLine);
		topFrame.Column.Should().Be(farewellColumn);
	}
}
