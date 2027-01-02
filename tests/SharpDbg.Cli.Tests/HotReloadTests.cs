using AwesomeAssertions;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

// applyDeltas: Edit and Continue / Hot Reload. The deltas are emitted in the test by Roslyn (Compilation.EmitDifference), as its EnC
// service emits them for dotnet watch and Visual Studio
public class HotReloadTests(ITestOutputHelper testOutputHelper)
{
	public const string Source = """
		using System;
		using System.Threading;

		static class Program
		{
			static void Main()
			{
				for (var i = 0; ; i++)
				{
					Console.WriteLine(Greeter.Greeting(i)); // loop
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
		}
		""";

	public static readonly string NewSource = Source.Replace("\"old \"", "\"new \"");

	[Fact]
	public void Initialize_AnnouncesHotReload()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;

		var capabilities = host.SendRequestSync(DebugAdapterProcessHelper.GetInitializeRequest());

		capabilities.AdditionalProperties?["supportsHotReload"]?.GetValue<bool>().Should().BeTrue();
	}

	[Fact]
	public async Task ApplyDeltas_WhileRunning_TheNextCallRunsTheNewCode()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForOutput("old ");

		// Nothing has inspected the module yet, which crashed the debugger in mscordbi (see ApplyModuleUpdates)
		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(NewSource, "Greeter.Greeting"));

		await host.WaitForOutput("new ");
	}

	[Fact]
	public async Task ApplyDeltas_StoppedAtABreakpoint_TheNextCallRunsTheNewCode()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee, breakpointLine: debuggee.LineOf("// loop"));
		using var _ = adapter;
		using var __ = host;
		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Breakpoint);

		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(NewSource, "Greeter.Greeting"));
		host.WithClearBreakpointsRequest(debuggee.SourcePath).WithContinueRequest();

		var output = await host.WaitForOutput("new ", "old ");
		output.Should().StartWith("new 0", "the stop was before the first call");
	}

	[Fact]
	public async Task ApplyDeltas_StoppedInTheUpdatedMethod_ThatCallFinishesWithTheOldCode()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee, breakpointLine: debuggee.LineOf("// greeting"));
		using var _ = adapter;
		using var __ = host;
		await host.WaitForStoppedEvent();

		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(NewSource, "Greeter.Greeting"));
		host.WithClearBreakpointsRequest(debuggee.SourcePath).WithContinueRequest();

		(await host.WaitForOutput("old ", "new ")).Should().StartWith("old 0");
		(await host.WaitForOutput("new ")).Should().StartWith("new 1");
	}

	[Fact]
	public async Task ApplyDeltas_TwoUpdates_TheSecondAppliesOnTheFirst()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForOutput("old ");

		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(NewSource, "Greeter.Greeting"));
		await host.WaitForOutput("new ");
		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(NewSource.Replace("\"new \"", "\"newer \""), "Greeter.Greeting"));
		await host.WaitForOutput("newer ");
	}

	[Fact]
	public async Task ApplyDeltas_LaunchedWithoutHotReload_IsRefused()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee, hotReload: false);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForOutput("old ");

		var update = TestHelper.ApplyDeltasRequest(debuggee, debuggee.EmitUpdate(NewSource, "Greeter.Greeting"));

		host.Invoking(h => h.SendRequestSync(update)).Should().Throw<DapRequestFailedException>().WithMessage("*launched with \"hotReload\": true*");
		await host.WaitForOutput("old ");
	}

	[Fact]
	public async Task ApplyDeltas_ForAModuleThatIsNotLoaded_IsRefused()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForOutput("old ");

		var update = new ApplyDeltasArguments { Updates = [new ModuleUpdate { ModuleId = Guid.NewGuid(), MetadataDelta = [1], IlDelta = [1] }] };

		host.Invoking(h => h.SendRequestSync(update)).Should().Throw<DapRequestFailedException>().WithMessage("*No loaded module has the MVID*");
		await host.WaitForOutput("old ");
	}
}
