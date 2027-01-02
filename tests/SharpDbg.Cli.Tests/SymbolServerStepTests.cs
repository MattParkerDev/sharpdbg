using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

/// <summary>
/// Stepping into framework code with symbolOptions: the PDB from a symbol server, the source through Source Link, and the
/// decompiled fallback when the server does not answer. The first test needs the network (msdl.microsoft.com, GitHub) and a
/// runtime whose symbols Microsoft publishes (Microsoft's build, not a distribution's source-built one).
/// </summary>
public class SymbolServerStepTests(ITestOutputHelper testOutputHelper) : IDisposable
{
	private static readonly string ListAddFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "ClassWithListAdd.cs");
	private const int ListAddLine = 8;
	private readonly string _cache = Directory.CreateTempSubdirectory("sharpdbg-symbolcache-").FullName;

	public void Dispose() => Directory.Delete(_cache, recursive: true);

	[Fact]
	public async Task StepIn_JustMyCodeOff_LoadsTheFrameworkSymbolsFromTheServer_AndTheSourceThroughSourceLink()
	{
		var symbolOptions = new JsonObject { ["searchMicrosoftSymbolServer"] = true, ["cachePath"] = _cache };
		var (host, threadId, disposable) = await StopAtListAdd(justMyCode: false, symbolOptions);
		using var _ = disposable;

		var stopwatch = Stopwatch.StartNew();
		var stop = await host.WithStepInRequest(threadId).WaitForStoppedEvent();
		stop.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		testOutputHelper.WriteLine($"Stopped after {stopwatch.Elapsed}");

		host.WithStackTraceRequest(stop.ThreadId!.Value, out var stackTrace, levels: 1);
		var frame = stackTrace.StackFrames.Single();
		frame.Name.Should().StartWith("System.Private.CoreLib.dll!System.Collections.Generic.List<int>.Add(");
		var source = frame.Source!;
		source.Path.Should().EndWith("/System/Collections/Generic/List.cs", "the path is the document's path in the PDB");
		source.SourceReference.Should().BeGreaterThan(0, "the file is not on disk, so the client asks for its text");
		source.Origin.Should().StartWith("Source Link: https://");
		var checksum = source.Checksums!.Single();
		checksum.Algorithm.Name.Should().Be("SHA256");

		var module = host.ReceivedEvents.OfType<ModuleEvent>().Last(e => e.Module.Name == "System.Private.CoreLib.dll").Module;
		module.SymbolStatus.Should().Be("Symbols loaded.");
		module.SymbolFilePath.Should().StartWith(_cache);

		var content = host.SendRequestSync(new SourceArguments { Source = source, SourceReference = source.SourceReference!.Value }).Content;
		content.Should().Contain("public void Add(T item)");
		var cached = Directory.EnumerateFiles(Path.Combine(_cache, "src"), "List.cs", SearchOption.AllDirectories).Single();
		Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cached))).Should().BeEquivalentTo(checksum.ChecksumValue, "the downloaded file is the one the runtime was built from");
		var lines = content.Split('\n');
		lines[frame.Line - 1].Should().Contain("_version++", "the stop is on Add's first line");
		host.ReceivedEvents.OfType<OutputEvent>().Select(e => e.Output).Should().Contain(line => line.StartsWith("Loaded symbols for 'System.Private.CoreLib.dll' from https://msdl.microsoft.com/download/symbols."));
		testOutputHelper.WriteLine($"{frame.Name} line {frame.Line} path={source.Path} sourceReference={source.SourceReference} origin={source.Origin} checksum={checksum.ChecksumValue}; module: {module.SymbolStatus} {module.SymbolFilePath}");
	}

	[Fact]
	public async Task StepIn_JustMyCodeOff_SymbolServerDoesNotAnswer_StopsInDecompiledCodeWithoutWaitingLong()
	{
		using var silent = new SilentServer();
		var symbolOptions = new JsonObject { ["searchPaths"] = new JsonArray(silent.Url), ["cachePath"] = _cache };
		var (host, threadId, disposable) = await StopAtListAdd(justMyCode: false, symbolOptions);
		using var _ = disposable;

		var stopwatch = Stopwatch.StartNew();
		host.WithStepInRequest(threadId);
		await host.WaitForEvent<OutputEvent>(e => e.Output.StartsWith("The symbols for 'System.Private.CoreLib.dll' are still downloading"), TimeSpan.FromSeconds(30));
		stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "a stop waits 10 s for symbols, then decompiles");
		// Decompiling all of System.Private.CoreLib takes a while the first time
		var stop = await host.WaitForEvent<StoppedEvent>(timeout: TimeSpan.FromMinutes(3));
		testOutputHelper.WriteLine($"Stopped after {stopwatch.Elapsed}");

		host.WithStackTraceRequest(stop.ThreadId!.Value, out var stackTrace, levels: 1);
		var source = stackTrace.StackFrames.Single().Source!;
		source.Origin.Should().Be("decompiled");
		var content = host.SendRequestSync(new SourceArguments { Source = source, SourceReference = source.SourceReference!.Value }).Content;
		content.Should().Contain("public void Add(T item)");
	}

	[Fact]
	public async Task StepIn_JustMyCodeOn_StepsOverFrameworkCode_AndSearchesNoSymbols()
	{
		using var server = new LocalHttpServer(_ => (404, null));
		var symbolOptions = new JsonObject { ["searchPaths"] = new JsonArray(server.Url), ["cachePath"] = _cache };
		var (host, threadId, disposable) = await StopAtListAdd(justMyCode: true, symbolOptions);
		using var _ = disposable;

		var stop = await host.WithStepInRequest(threadId).WaitForStoppedEvent();

		stop.ReadStopInfo().Should().Be((ListAddFile, ListAddLine + 1, 3));
		server.Requests.Should().BeEmpty();
	}

	private async Task<(DebugProtocolHost, int, IDisposable)> StopAtListAdd(bool justMyCode, JsonObject symbolOptions)
	{
		var startSuspended = true;
		var (host, adapter, process) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		var disposable = new Disposables(host, new ProcessKiller(process), adapter);
		host.WithInitializeRequest();
		var attach = DebugAdapterProcessHelper.GetAttachRequest(process.Id, justMyCode);
		attach.AdditionalProperties!["symbolOptions"] = symbolOptions;
		host.SendRequestSync(attach);
		await host.WaitForInitializedEvent();
		host
			.WithBreakpointsRequest([ListAddLine], ListAddFile)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(process.Id, startSuspended);
		var stop = await host.WaitForStoppedEvent();
		stop.ReadStopInfo().Should().Be((ListAddFile, ListAddLine, 3));
		return (host, stop.ThreadId!.Value, disposable);
	}

	private sealed class Disposables(params IDisposable[] disposables) : IDisposable
	{
		public void Dispose()
		{
			foreach (var disposable in disposables) disposable.Dispose();
		}
	}
}
