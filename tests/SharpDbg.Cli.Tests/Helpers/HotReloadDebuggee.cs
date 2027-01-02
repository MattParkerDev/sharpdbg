using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace SharpDbg.Cli.Tests.Helpers;

/// <summary>
/// A console app compiled by the test with Roslyn, so the test can emit Edit and Continue deltas against it with
/// <see cref="Compilation.EmitDifference(EmitBaseline, IEnumerable{SemanticEdit}, Func{ISymbol, bool}, Stream, Stream, Stream, CancellationToken)"/>,
/// the API Roslyn's EnC service (dotnet watch, Visual Studio) emits them with
/// </summary>
/// <remarks>
/// It is written to a temporary folder as Program.cs, Program.dll, its portable PDB and runtimeconfig, built like a Debug build,
/// and runs on the runtime the tests run on
/// </remarks>
public sealed class HotReloadDebuggee : IDisposable
{
	private static readonly ImmutableArray<MetadataReference> References =
	[
		.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
			.Where(path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Console.dll" or "System.Threading.dll" or "System.Private.CoreLib.dll" or "System.Threading.Thread.dll")
			.Select(path => MetadataReference.CreateFromFile(path))
	];

	private CSharpCompilation _compilation;
	private EmitBaseline _baseline;

	public string Folder { get; }
	public string SourcePath { get; }
	public string ProgramPath { get; }
	public Guid ModuleId { get; }

	public HotReloadDebuggee(string source)
	{
		Folder = Directory.CreateTempSubdirectory("sharpdbg-hotreload-").FullName;
		SourcePath = Path.Combine(Folder, "Program.cs");
		ProgramPath = Path.Combine(Folder, "Program.dll");
		File.WriteAllText(SourcePath, source);
		_compilation = CSharpCompilation.Create("Program", [Parse(source)], References,
			new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Debug));

		using var peStream = new MemoryStream();
		using var pdbStream = new MemoryStream();
		var result = _compilation.Emit(peStream, pdbStream, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: Path.ChangeExtension(ProgramPath, ".pdb")));
		if (result.Success is false) throw new InvalidOperationException($"The debuggee does not compile: {string.Join(", ", result.Diagnostics)}");
		File.WriteAllBytes(ProgramPath, peStream.ToArray());
		File.WriteAllBytes(Path.ChangeExtension(ProgramPath, ".pdb"), pdbStream.ToArray());
		File.WriteAllText(Path.ChangeExtension(ProgramPath, ".runtimeconfig.json"),
			$$"""{ "runtimeOptions": { "tfm": "net{{Environment.Version.Major}}.{{Environment.Version.Minor}}", "framework": { "name": "Microsoft.NETCore.App", "version": "{{Environment.Version}}" } } }""");

		var module = ModuleMetadata.CreateFromImage(peStream.ToArray());
		ModuleId = module.GetModuleVersionId();
		var debugInformation = ReadEditAndContinueDebugInformation(pdbStream.ToArray());
		var peReader = new PEReader(peStream.ToArray().ToImmutableArray());
		var metadataReader = peReader.GetMetadataReader();
		_baseline = EmitBaseline.CreateInitialBaseline(_compilation, module,
			handle => debugInformation.TryGetValue(handle, out var info) ? info : default,
			handle => metadataReader.GetMethodDefinition(handle).RelativeVirtualAddress is var rva and > 0 ? peReader.GetMethodBody(rva).LocalSignature : default,
			hasPortableDebugInformation: true);
	}

	/// <summary>
	/// Emits the deltas that take the debuggee from its current source to <paramref name="newSource"/>, in which the methods named
	/// <c>Type.Method</c> in <paramref name="updatedMethods"/> changed, and writes the new source to <see cref="SourcePath"/> as an editor would
	/// </summary>
	public HotReloadDelta EmitUpdate(string newSource, params string[] updatedMethods)
	{
		var newCompilation = _compilation.ReplaceSyntaxTree(_compilation.SyntaxTrees.Single(), Parse(newSource));
		var edits = updatedMethods.Select(name => new SemanticEdit(SemanticEditKind.Update, FindMethod(_compilation, name), FindMethod(newCompilation, name))).ToList();
		using var metadataStream = new MemoryStream();
		using var ilStream = new MemoryStream();
		using var pdbStream = new MemoryStream();
		var result = newCompilation.EmitDifference(_baseline, edits, _ => false, metadataStream, ilStream, pdbStream);
		if (result.Success is false || result.Baseline is null) throw new InvalidOperationException($"The update does not compile: {string.Join(", ", result.Diagnostics)}");
		_compilation = newCompilation;
		_baseline = result.Baseline;
		File.WriteAllText(SourcePath, newSource);
		return new HotReloadDelta(metadataStream.ToArray(), ilStream.ToArray(), pdbStream.ToArray(), [.. result.ChangedTypes.Select(type => MetadataTokens.GetToken(type))]);
	}

	/// <summary>The 1-based line in the current source that holds <paramref name="text"/></summary>
	public int LineOf(string text) => File.ReadAllLines(SourcePath).Index().First(line => line.Item.Contains(text)).Index + 1;

	private SyntaxTree Parse(string source) => CSharpSyntaxTree.ParseText(source, path: SourcePath, encoding: System.Text.Encoding.UTF8);

	private static IMethodSymbol FindMethod(Compilation compilation, string name)
	{
		var separator = name.LastIndexOf('.');
		return compilation.GetTypeByMetadataName(name[..separator])!.GetMembers(name[(separator + 1)..]).OfType<IMethodSymbol>().Single();
	}

	// The local slot and lambda maps Roslyn wrote for each method, which it needs to keep the locals and lambdas of an updated method
	private static Dictionary<MethodDefinitionHandle, EditAndContinueMethodDebugInformation> ReadEditAndContinueDebugInformation(byte[] pdb)
	{
		var localSlotMap = new Guid("755F52A8-91C5-45BE-B4B8-209571E552BD");
		var lambdaMap = new Guid("A643004C-0240-496F-A783-30D64F4979DE");
		using var provider = MetadataReaderProvider.FromPortablePdbImage(pdb.ToImmutableArray());
		var reader = provider.GetMetadataReader();
		var result = new Dictionary<MethodDefinitionHandle, EditAndContinueMethodDebugInformation>();
		foreach (var methodHandle in reader.MethodDebugInformation)
		{
			var definitionHandle = methodHandle.ToDefinitionHandle();
			ImmutableArray<byte> slots = default, lambdas = default;
			foreach (var cdiHandle in reader.GetCustomDebugInformation(definitionHandle))
			{
				var cdi = reader.GetCustomDebugInformation(cdiHandle);
				var kind = reader.GetGuid(cdi.Kind);
				if (kind == localSlotMap) slots = reader.GetBlobContent(cdi.Value);
				else if (kind == lambdaMap) lambdas = reader.GetBlobContent(cdi.Value);
			}
			result[definitionHandle] = EditAndContinueMethodDebugInformation.Create(slots.IsDefault ? [] : slots, lambdas.IsDefault ? [] : lambdas);
		}
		return result;
	}

	public void Dispose()
	{
		try
		{
			Directory.Delete(Folder, recursive: true);
		}
		catch (IOException)
		{
			// The debuggee may still hold its files for a moment
		}
	}
}

/// <summary>The deltas of one update, and the TypeDef tokens of the types it changed</summary>
public sealed record HotReloadDelta(byte[] MetadataDelta, byte[] IlDelta, byte[] PdbDelta, int[] UpdatedTypes);
