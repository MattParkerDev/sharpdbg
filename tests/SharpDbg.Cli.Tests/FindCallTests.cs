using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

/// <summary>
/// Which call a frame waits for (<see cref="ModuleMetadataReader.FindCall"/>). The machine code of precompiled assemblies, such as the framework's,
/// is mapped so coarsely that one part covers several statements: seen with Enumerable.Select(...).ToArray()
/// </summary>
public class FindCallTests
{
	// Lines of the source below
	private const int Source = 5, Fill = 7, Return = 8, Twice = 17;

	private static readonly Dictionary<string, int> Tokens = [];
	private static readonly ModuleMetadataReader Reader = Compile("""
		static class C
		{
			static int[] ToArray(int[] argument)
			{
				var source = argument.Clone();
				var result = new int[argument.Length];
				Fill(source, result);
				return result;
			}
			static void Nesting()
			{
				Outer(Inner());
			}
			static void Repeating()
			{
				Inner();
				Inner();
			}
			static void Fill(object source, int[] result) { }
			static int Inner() => 1;
			static void Outer(int value) { }
		}
		""");

	[Theory]
	[InlineData("Fill")]
	[InlineData("Lambda")] // Fill is inlined, and its callee is above
	[InlineData(null)]
	public void APartOfSeveralStatements_ThatEndsWithTheCall(string? callee)
		=> Line("ToArray", 0, OffsetOf("ToArray", Return), OffsetOf("ToArray", Return), callee).Should().Be(Fill);

	[Fact]
	public void TheCalleeTellsAnEarlierCall()
		=> Line("ToArray", 0, OffsetOf("ToArray", Return), OffsetOf("ToArray", Return), "Clone").Should().Be(Source);

	[Fact]
	public void AReturnOffsetThatIsOnlyTheStartOfThePart_GivesTheCallOfTheCallee()
		=> Line("ToArray", 0, int.MaxValue, 0, "Fill").Should().Be(Fill);

	[Fact]
	public void AReturnOffsetThatIsOnlyTheStart_WithAnUnknownCallee_StaysThere()
		=> Line("ToArray", 0, int.MaxValue, 0, "Lambda").Should().Be(Source);

	[Fact]
	public void APartWithoutACall_IsLookedUpBeforeTheReturnOffset()
		=> Line("ToArray", OffsetOf("ToArray", Return) - 1, OffsetOf("ToArray", Return), OffsetOf("ToArray", Return), "Fill").Should().Be(Fill);

	[Fact]
	public void WhatFollowsTheCallIsLeftOut_AndTheFrameContinuesInAnotherPart()
		=> Line("ToArray", OffsetOf("ToArray", Fill), OffsetOf("ToArray", Return), 0, "Lambda").Should().Be(Fill);

	[Fact]
	public void ACallInTheArgumentsOfAnother_IsTheOneTheFrameWaitsFor()
	{
		var token = Token("Nesting");
		var inner = Reader.FindCall(token, 0, int.MaxValue, 0, "Inner");
		var outer = Reader.FindCall(token, 0, int.MaxValue, 0, "Outer");
		inner.Should().BeLessThan(outer);
		Reader.FindCall(token, 0, int.MaxValue, outer + 5, "Inner").Should().Be(inner);
	}

	[Fact]
	public void OfTwoCallsOfOneMethod_TheLastBeforeTheReturnOffsetIsMeant()
		=> Line("Repeating", 0, int.MaxValue, OffsetOf("Repeating", Twice) + 5, "Inner").Should().Be(Twice);

	private static int Line(string method, int start, int end, int returnOffset, string? callee)
		=> LineAt(method, Reader.FindCall(Token(method), start, end, returnOffset, callee));

	private static int LineAt(string method, int offset) => Reader.GetSourceLocationForOffset(Token(method), offset)!.Value.startLine;

	// The first offset of the line's statement
	private static int OffsetOf(string method, int line) => Enumerable.Range(0, 256).First(offset => LineAt(method, offset) == line);

	private static int Token(string method) => Tokens[method];

	private static ModuleMetadataReader Compile(string source)
	{
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(path => (MetadataReference)MetadataReference.CreateFromFile(path));
		var compilation = CSharpCompilation.Create("calls", [CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: "/calls.cs")], references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
		using var image = new MemoryStream();
		compilation.Emit(image, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded)).Success.Should().BeTrue();
		image.Position = 0;
		using (var pe = new PEReader(image, PEStreamOptions.LeaveOpen))
		{
			var metadata = pe.GetMetadataReader();
			foreach (var handle in metadata.MethodDefinitions) Tokens[metadata.GetString(metadata.GetMethodDefinition(handle).Name)] = MetadataTokens.GetToken(handle);
		}
		return ModuleMetadataReader.TryLoadFromBytes(image.ToArray())!;
	}
}
