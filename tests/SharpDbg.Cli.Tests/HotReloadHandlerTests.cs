using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

// After applyDeltas the debuggee's [MetadataUpdateHandler]s run, as dotnet watch runs them: ClearCache, then UpdateApplication, with the updated types
public class HotReloadHandlerTests(ITestOutputHelper testOutputHelper)
{
	private const string Source = """
		using System;
		using System.Reflection.Metadata;
		using System.Threading.Tasks;

		[assembly: MetadataUpdateHandler(typeof(Handler))]

		static class Handler
		{
			public static void ClearCache(Type[] types) => Console.WriteLine("ClearCache " + Describe(types));
			public static void UpdateApplication(Type[] types) => Console.WriteLine("UpdateApplication " + Describe(types));
			static string Describe(Type[] types) => types is null ? "null" : string.Join(",", Array.ConvertAll(types, type => type.FullName));
		}

		static class Program
		{
			static void Main()
			{
				for (var i = 0; ; i++)
				{
					Console.WriteLine(Greeter.Greeting(i)); // loop
					Task.Delay(20).Wait();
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

	private static readonly string NewSource = Source.Replace("\"old \"", "\"new \"");

	[Fact]
	public async Task ApplyDeltas_WhileRunning_RunsTheHandlersWithTheUpdatedTypes()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForOutput("old ");

		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(NewSource, "Greeter.Greeting"));

		// The debuggee is not stopped: the handlers run when its timer fires, without a stop
		(await host.WaitForOutput("ClearCache", "UpdateApplication")).Should().Be("ClearCache Greeter");
		(await host.WaitForOutput("UpdateApplication")).Should().Be("UpdateApplication Greeter");
		await host.WaitForOutput("new ");
		host.ReceivedEvents.OfType<StoppedEvent>().Should().BeEmpty();
	}

	[Fact]
	public async Task ApplyDeltas_StoppedAtABreakpoint_RunsTheHandlersBeforeTheResponse()
	{
		using var debuggee = new HotReloadDebuggee(Source);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee, breakpointLine: debuggee.LineOf("// loop"));
		using var _ = adapter;
		using var __ = host;
		var stoppedEvent = await host.WaitForStoppedEvent();

		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(NewSource, "Greeter.Greeting"));

		(await host.WaitForOutput("ClearCache", "UpdateApplication", "new ")).Should().Be("ClearCache Greeter");
		(await host.WaitForOutput("UpdateApplication", "new ")).Should().Be("UpdateApplication Greeter");
		// Still stopped where it was
		host.GetTopStackFrame(stoppedEvent.ThreadId!.Value).Line.Should().Be(debuggee.LineOf("// loop"));
		host.WithClearBreakpointsRequest(debuggee.SourcePath).WithContinueRequest();
		(await host.WaitForOutput("new ", "old ")).Should().StartWith("new ");
	}

	[Fact]
	public async Task ApplyDeltas_AHandlerThatThrows_IsReported_AndTheOthersRun()
	{
		var throwingSource = Source.Replace("""public static void ClearCache(Type[] types) => Console.WriteLine("ClearCache " + Describe(types));""",
			"""public static void ClearCache(Type[] types) => throw new InvalidOperationException("cache broken");""");
		using var debuggee = new HotReloadDebuggee(throwingSource);
		var (host, adapter) = await TestHelper.LaunchHotReload(testOutputHelper, debuggee);
		using var _ = adapter;
		using var __ = host;
		await host.WaitForOutput("old ");

		host.WithApplyDeltasRequest(debuggee, debuggee.EmitUpdate(throwingSource.Replace("\"old \"", "\"new \""), "Greeter.Greeting"));

		(await host.WaitForOutput("UpdateApplication")).Should().Be("UpdateApplication Greeter");
		var report = await host.WaitForEvent<OutputEvent>(e => e.Output.Contains("metadata update handler"));
		report.Output.Should().Contain("Handler.ClearCache").And.Contain("InvalidOperationException");
		await host.WaitForOutput("new ");
	}
}
