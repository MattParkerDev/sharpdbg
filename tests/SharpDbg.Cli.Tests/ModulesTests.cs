using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class ModulesTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string GotoFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "GotoClass.cs");

	[Fact]
	public async Task Modules_ReturnTheLoadedModulesAsTheirEventsDescribeThem()
	{
		var (host, disposable) = await StopInGotoClass();
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		var response = host.SendRequestSync(new ModulesArguments());

		response.Modules.Should().Equal(ModulesFromEvents(host));
		response.TotalModules.Should().Be(response.Modules.Count);
		response.Modules.Select(m => m.Id).Should().OnlyHaveUniqueItems();

		var appPath = Path.JoinFromGitRoot("artifacts", "bin", "DebuggableConsoleApp", "debug", "DebuggableConsoleApp.dll");
		var app = response.Modules.Single(m => m.Name == "DebuggableConsoleApp.dll");
		app.Path.Should().BeEquivalentTo(appPath);
		app.IsOptimized.Should().BeFalse();
		app.IsUserCode.Should().BeTrue();
		app.Version.Should().Be("1.00.0.0");
		app.SymbolStatus.Should().Be("Symbols loaded.");
		app.SymbolFilePath.Should().BeEquivalentTo(Path.ChangeExtension(appPath, ".pdb"));

		var coreLib = response.Modules.Single(m => m.Name == "System.Private.CoreLib.dll");
		coreLib.IsOptimized.Should().BeTrue();
		coreLib.IsUserCode.Should().BeFalse();
		coreLib.SymbolFilePath.Should().BeNull();
	}

	[Fact]
	public async Task Modules_ArePaged()
	{
		var (host, disposable) = await StopInGotoClass();
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		var all = host.SendRequestSync(new ModulesArguments()).Modules;
		all.Count.Should().BeGreaterThan(5);

		Modules(host, startModule: 2, moduleCount: 3).Should().Equal(all.Skip(2).Take(3));
		Modules(host, startModule: 1, moduleCount: 0).Should().Equal(all.Skip(1), "a count of 0 means the rest");

		var pastTheEnd = host.SendRequestSync(new ModulesArguments { StartModule = all.Count + 10, ModuleCount = 5 });
		pastTheEnd.Modules.Should().BeEmpty();
		pastTheEnd.TotalModules.Should().Be(all.Count);
	}

	private async Task<(DebugProtocolHost, IDisposable)> StopInGotoClass()
	{
		var startSuspended = true;
		var (host, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		var disposable = new CompositeDisposable(host, new ProcessKiller(p2), adapter);

		await host
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();
		host
			.WithBreakpointsRequest([8], GotoFile)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);
		(await host.WaitForStoppedEvent()).ReadStopInfo().Should().Be((GotoFile, 8, 3));
		return (host, disposable);
	}

	// The modules as the module events left them, in the order they were first reported
	private static List<Module> ModulesFromEvents(DebugProtocolHost host)
	{
		var modules = new List<Module>();
		foreach (var moduleEvent in host.ReceivedEvents.OfType<ModuleEvent>())
		{
			var index = modules.FindIndex(m => m.Id == moduleEvent.Module.Id);
			if (moduleEvent.Reason == ModuleEvent.ReasonValue.New) modules.Add(moduleEvent.Module);
			else if (moduleEvent.Reason == ModuleEvent.ReasonValue.Changed) modules[index] = moduleEvent.Module;
			else if (moduleEvent.Reason == ModuleEvent.ReasonValue.Removed) modules.RemoveAt(index);
		}
		return modules;
	}

	private static IReadOnlyList<Module> Modules(DebugProtocolHost host, int? startModule = null, int? moduleCount = null) =>
		host.SendRequestSync(new ModulesArguments { StartModule = startModule, ModuleCount = moduleCount }).Modules;

	private sealed class CompositeDisposable(params IDisposable[] disposables) : IDisposable
	{
		public void Dispose()
		{
			foreach (var disposable in disposables) disposable.Dispose();
		}
	}
}
