using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SharpDbg.Infrastructure.Symbols;

/// <summary>
/// The key of a module's portable PDB in a symbol store (SSQP, the protocol of msdl.microsoft.com and symbols.nuget.org):
/// <c>&lt;pdb name&gt;/&lt;guid&gt;ffffffff/&lt;pdb name&gt;</c>, lower case. Servers that check checksums (symbols.nuget.org)
/// get the module's PDB checksums in the SymbolChecksum header.
/// </summary>
public sealed record SymbolStoreKey(string PdbFileName, Guid Guid, uint Stamp, IReadOnlyList<string> Checksums)
{
	public string Key
	{
		get
		{
			var name = PdbFileName.ToLowerInvariant();
			return $"{name}/{Guid:N}ffffffff/{name}";
		}
	}

	/// <summary>The value of the SymbolChecksum header, e.g. SHA256:0123ABCD, or null without checksums</summary>
	public string? ChecksumHeader => Checksums.Count is 0 ? null : string.Join(";", Checksums);

	/// <summary>The id a matching PDB carries in its header</summary>
	public BlobContentId PdbId => new(Guid, Stamp);

	/// <summary>The key of the portable PDB the module was built with, or null (no CodeView entry for a portable PDB)</summary>
	public static SymbolStoreKey? FromPeReader(PEReader peReader)
	{
		var entries = peReader.ReadDebugDirectory();
		// A portable PDB's CodeView entry has minor version 0x504d ("PM")
		var codeView = entries.FirstOrDefault(entry => entry.Type is DebugDirectoryEntryType.CodeView && entry.MinorVersion is 0x504d);
		if (codeView.Type is not DebugDirectoryEntryType.CodeView) return null;
		var data = peReader.ReadCodeViewDebugDirectoryData(codeView);
		var fileName = Path.GetFileName(data.Path.Replace('\\', '/'));
		if (string.IsNullOrEmpty(fileName)) return null;
		var checksums = entries
			.Where(entry => entry.Type is DebugDirectoryEntryType.PdbChecksum)
			.Select(entry => peReader.ReadPdbChecksumDebugDirectoryData(entry))
			.Select(checksum => $"{checksum.AlgorithmName}:{Convert.ToHexString(checksum.Checksum.AsSpan())}")
			.ToList();
		return new SymbolStoreKey(fileName, data.Guid, codeView.Stamp, checksums);
	}
}
