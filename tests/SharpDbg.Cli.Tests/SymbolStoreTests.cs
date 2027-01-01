using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.Infrastructure.Symbols;

namespace SharpDbg.Cli.Tests;

/// <summary>Symbol store keys, symbol downloads and the sources of documents that are not on disk, without a debuggee</summary>
public class SymbolStoreTests : IDisposable
{
	private static readonly string AppDll = Path.JoinFromGitRoot("artifacts", "bin", "DebuggableConsoleApp", "debug", "DebuggableConsoleApp.dll");
	private readonly string _work = Directory.CreateTempSubdirectory("sharpdbg-symbols-").FullName;

	public void Dispose() => Directory.Delete(_work, recursive: true);

	private static SymbolStoreKey AppKey()
	{
		using var pe = new PEReader(File.OpenRead(AppDll));
		return SymbolStoreKey.FromPeReader(pe)!;
	}

	[Fact]
	public void Key_IsTheSymbolStoreKeyOfThePortablePdb_WithTheChecksums()
	{
		var key = AppKey();

		key.Key.Should().Be($"debuggableconsoleapp.pdb/{key.Guid:N}ffffffff/debuggableconsoleapp.pdb");
		key.ChecksumHeader.Should().StartWith("SHA256:");
		SymbolLocator.IsMatchingPdb(File.ReadAllBytes(Path.ChangeExtension(AppDll, ".pdb")), key).Should().BeTrue();
		SymbolLocator.IsMatchingPdb(Encoding.UTF8.GetBytes("not a pdb"), key).Should().BeFalse();
	}

	[Fact]
	public async Task Locator_DownloadsFromTheServer_WithTheChecksumHeader_AndKeepsItInTheCache()
	{
		var key = AppKey();
		var pdb = File.ReadAllBytes(Path.ChangeExtension(AppDll, ".pdb"));
		using var server = new LocalHttpServer(request => request.Url!.AbsolutePath == $"/symbols/{key.Key}" ? (200, pdb) : (404, null));
		var cache = Path.Combine(_work, "cache");
		var progress = new List<string>();

		using (var locator = new SymbolLocator(new SymbolOptions { SearchPaths = [$"{server.Url}/symbols/"], CachePath = cache }, progress.Add))
		{
			var found = await locator.FindAsync("DebuggableConsoleApp.dll", key);

			found.Should().Be(Path.Combine(cache, SymbolLocator.KeyPath(key)));
			File.ReadAllBytes(found!).Should().Equal(pdb);
			server.Requests.Should().ContainSingle().Which.SymbolChecksum.Should().Be(key.ChecksumHeader);
			progress.Should().Equal($"Loading symbols for 'DebuggableConsoleApp.dll' from {server.Url}/symbols.", $"Loaded symbols for 'DebuggableConsoleApp.dll' from {server.Url}/symbols.");
			(await locator.FindAsync("DebuggableConsoleApp.dll", key)).Should().Be(found, "a second search is the first one");
		}

		using var offline = new SymbolLocator(new SymbolOptions { SearchPaths = ["http://127.0.0.1:9/"], CachePath = cache });
		(await offline.FindAsync("DebuggableConsoleApp.dll", key)).Should().Be(Path.Combine(cache, SymbolLocator.KeyPath(key)), "the cache is searched before the servers");
		server.Requests.Should().ContainSingle();
	}

	[Fact]
	public async Task Locator_RefusesAFileThatIsNotTheModulesPdb_AndGoesOnToTheNextServer()
	{
		var key = AppKey();
		var pdb = File.ReadAllBytes(Path.ChangeExtension(AppDll, ".pdb"));
		using var wrong = new LocalHttpServer(_ => (200, Encoding.UTF8.GetBytes("<html>login</html>")));
		using var right = new LocalHttpServer(_ => (200, pdb));
		using var locator = new SymbolLocator(new SymbolOptions { SearchPaths = [wrong.Url, right.Url], CachePath = Path.Combine(_work, "cache") });

		var found = await locator.FindAsync("DebuggableConsoleApp.dll", key);

		found.Should().NotBeNull();
		wrong.Requests.Should().ContainSingle();
		right.Requests.Should().ContainSingle();
	}

	[Fact]
	public async Task Locator_FindsThePdbInASearchFolder_WithoutAServer()
	{
		var key = AppKey();
		var folder = Path.Combine(_work, "folder");
		Directory.CreateDirectory(folder);
		File.Copy(Path.ChangeExtension(AppDll, ".pdb"), Path.Combine(folder, "DebuggableConsoleApp.pdb"));
		using var locator = new SymbolLocator(new SymbolOptions { SearchPaths = [folder], CachePath = Path.Combine(_work, "cache") });

		(await locator.FindAsync("DebuggableConsoleApp.dll", key)).Should().Be(Path.Combine(folder, "DebuggableConsoleApp.pdb"));
	}

	[Fact]
	public async Task Locator_WithAnUnreachableServer_FindsNothing_AndSaysSo()
	{
		var progress = new List<string>();
		using var locator = new SymbolLocator(new SymbolOptions { SearchPaths = ["http://127.0.0.1:9"], CachePath = Path.Combine(_work, "cache") }, progress.Add);

		(await locator.FindAsync("DebuggableConsoleApp.dll", AppKey())).Should().BeNull();
		progress.Should().EndWith("No symbols for 'DebuggableConsoleApp.dll' found on the symbol servers.");
	}

	[Fact]
	public void Options_ListTheServersInOrder_AndTheWellKnownOnesWhenAsked()
	{
		new SymbolOptions().IsEnabled.Should().BeFalse("nothing is searched unless asked");
		var options = new SymbolOptions { SearchPaths = ["https://symbols.example/", "/local/symbols"], SearchMicrosoftSymbolServer = true, SearchNuGetOrgSymbolServer = true };
		options.Servers.Should().Equal("https://symbols.example", SymbolOptions.MicrosoftSymbolServer, SymbolOptions.NuGetOrgSymbolServer);
		options.Folders.Should().Equal("/local/symbols");
		options.IsEnabled.Should().BeTrue();
	}

	[Theory]
	[InlineData(null, new[] { "Newtonsoft.*" }, null, "Newtonsoft.Json.dll", false)]
	[InlineData(null, new[] { "Newtonsoft.*" }, null, "System.Private.CoreLib.dll", true)]
	[InlineData("loadAllButExcluded", new[] { "system.private.corelib" }, null, "System.Private.CoreLib.dll", false)]
	[InlineData("loadOnlyIncluded", null, new[] { "System.*.dll" }, "System.Linq.dll", true)]
	[InlineData("loadOnlyIncluded", null, new[] { "System.*.dll" }, "Newtonsoft.Json.dll", false)]
	[InlineData("loadOnlyIncluded", null, new[] { "Newtonsoft.Js?n.dll" }, "Newtonsoft.Json.dll", true)]
	public void ModuleFilter_IncludesAndExcludesByNameWithWildcards(string? mode, string[]? excluded, string[]? included, string module, bool searched)
	{
		var options = new SymbolOptions { ModuleFilter = new SymbolModuleFilter { Mode = mode, ExcludedModules = excluded?.ToList(), IncludedModules = included?.ToList() } };
		options.ShouldSearch(module).Should().Be(searched);
	}

	[Fact]
	public void SourceLinkMap_MapsPrefixesAndExactPaths_TheLongestPrefixWins()
	{
		var map = SourceLinkMap.TryParse("""
			{"documents": {
				"/_/*": "https://raw.githubusercontent.com/dotnet/runtime/abc/*",
				"/_/src/generated/*": "https://example.com/gen/*",
				"C:\\src\\lib\\*": "https://example.com/lib/*",
				"/_/exact.cs": "https://example.com/the-exact-file",
				"/_/bad/*": "https://example.com/no-star"
			}}
			""")!;

		map.GetUrl("/_/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/List.cs")
			.Should().Be("https://raw.githubusercontent.com/dotnet/runtime/abc/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/List.cs");
		map.GetUrl("/_/src/generated/File 1.cs").Should().Be("https://example.com/gen/File%201.cs");
		map.GetUrl(@"C:\src\lib\Sub\Class.cs").Should().Be("https://example.com/lib/Sub/Class.cs");
		map.GetUrl("/_/exact.cs").Should().Be("https://example.com/the-exact-file");
		map.GetUrl("/elsewhere/File.cs").Should().BeNull();
		SourceLinkMap.TryParse("not json").Should().BeNull();
	}

	[Fact]
	public void Checksum_AcceptsTheTextAsBuilt_OrWithCrLfLineEnds_NothingElse()
	{
		var lf = Encoding.UTF8.GetBytes("class A\n{\n}\n");
		var crlf = Encoding.UTF8.GetBytes("class A\r\n{\r\n}\r\n");

		DocumentSources.MatchChecksum(lf, new DocumentChecksum("SHA256", SHA256.HashData(lf))).Should().Equal(lf);
		DocumentSources.MatchChecksum(lf, new DocumentChecksum("SHA256", SHA256.HashData(crlf))).Should().Equal(crlf, "built on Windows, stored with LF in git");
		DocumentSources.MatchChecksum(lf, new DocumentChecksum("SHA1", SHA1.HashData(crlf))).Should().Equal(crlf);
		DocumentSources.MatchChecksum(Encoding.UTF8.GetBytes("class B\n"), new DocumentChecksum("SHA256", SHA256.HashData(lf))).Should().BeNull();
		DocumentSources.MatchChecksum(lf, null).Should().Equal(lf, "without a checksum the text is taken as it is");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void EmbeddedSource_IsReadFromThePdb_CompressedOrNot(bool compressed)
	{
		var text = Encoding.UTF8.GetBytes("// generated\nclass Generated { }\n");
		using var provider = MetadataReaderProvider.FromPortablePdbImage(BuildPdb([("/_/obj/Generated.cs", text, Embed: true, compressed)], sourceLinkJson: null));
		var pdb = provider.GetMetadataReader();
		var document = DocumentSources.FindDocument(pdb, "/_/obj/Generated.cs");

		DocumentSources.TryGetEmbeddedSource(pdb, document).Should().Equal(text);
		DocumentSources.GetChecksum(pdb, document)!.Hash.Should().Equal(SHA256.HashData(text));
		DocumentSources.FindDocument(pdb, "/_/obj/Other.cs").IsNil.Should().BeTrue();
	}

	[Fact]
	public async Task SourceLinkFetcher_DownloadsChecksTheChecksum_AndKeepsTheFileInTheCache()
	{
		var text = Encoding.UTF8.GetBytes("public class List { }\n");
		using var server = new LocalHttpServer(request => request.Url!.AbsolutePath switch
		{
			"/repo/sha/src/List.cs" => (200, text),
			"/repo/sha/src/Changed.cs" => (200, Encoding.UTF8.GetBytes("changed since the build\n")),
			_ => (404, null)
		});
		using var pdbProvider = MetadataReaderProvider.FromPortablePdbImage(BuildPdb([("/_/src/List.cs", text, Embed: false, false)], $$$"""{"documents":{"/_/*":"{{{server.Url}}}/repo/sha/*"}}"""));
		var pdb = pdbProvider.GetMetadataReader();
		var url = DocumentSources.TryGetSourceLinkMap(pdb)!.GetUrl("/_/src/List.cs")!;
		var checksum = DocumentSources.GetChecksum(pdb, DocumentSources.FindDocument(pdb, "/_/src/List.cs"));
		var cache = Path.Combine(_work, "cache");
		using var http = new HttpClient();

		(await new SourceLinkFetcher(http, cache).FetchAsync(url, checksum)).Should().Equal(text);
		var cached = Path.Combine(cache, "src", "127.0.0.1", "repo", "sha", "src", "List.cs");
		File.ReadAllBytes(cached).Should().Equal(text);
		(await new SourceLinkFetcher(http, cache).FetchAsync(url, checksum)).Should().Equal(text);
		server.Requests.Should().ContainSingle("the second fetcher takes the cached file");

		var progress = new List<string>();
		(await new SourceLinkFetcher(http, cache, progress.Add).FetchAsync($"{server.Url}/repo/sha/src/Changed.cs", checksum)).Should().BeNull();
		progress.Should().Contain(line => line.Contains("does not match the checksum"));
	}

	/// A portable PDB with only documents (hash SHA-256, optionally their text embedded) and a Source Link map
	internal static ImmutableArray<byte> BuildPdb((string Path, byte[] Text, bool Embed, bool Compressed)[] documents, string? sourceLinkJson)
	{
		var metadata = new MetadataBuilder();
		var sha256 = metadata.GetOrAddGuid(new Guid("8829d00f-11b8-4213-878b-770e8597ac16"));
		var csharp = metadata.GetOrAddGuid(new Guid("3f5162f8-07c6-11d3-9053-00c04fa302a1"));
		foreach (var (path, text, embed, compressed) in documents)
		{
			var document = metadata.AddDocument(metadata.GetOrAddDocumentName(path), sha256, metadata.GetOrAddBlob(SHA256.HashData(text)), csharp);
			if (embed is false) continue;
			var blob = new BlobBuilder();
			if (compressed)
			{
				blob.WriteInt32(text.Length);
				using var deflated = new MemoryStream();
				using (var deflate = new DeflateStream(deflated, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(text);
				blob.WriteBytes(deflated.ToArray());
			}
			else
			{
				blob.WriteInt32(0);
				blob.WriteBytes(text);
			}
			metadata.AddCustomDebugInformation(document, metadata.GetOrAddGuid(new Guid("0E8A571B-6926-466E-B4AD-8AB04611F5FE")), metadata.GetOrAddBlob(blob));
		}
		if (sourceLinkJson is not null)
			metadata.AddCustomDebugInformation(EntityHandle.ModuleDefinition, metadata.GetOrAddGuid(new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A")), metadata.GetOrAddBlob(Encoding.UTF8.GetBytes(sourceLinkJson)));
		var builder = new PortablePdbBuilder(metadata, ImmutableArray.Create(new int[MetadataTokens.TableCount]), default);
		var output = new BlobBuilder();
		builder.Serialize(output);
		return output.ToImmutableArray();
	}
}
