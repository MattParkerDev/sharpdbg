using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Security.Cryptography;
using System.Text;

namespace SharpDbg.Infrastructure.Symbols;

/// <summary>Where the text of a PDB document comes from when it is not on disk</summary>
public enum DocumentSourceKind
{
	None,
	/// <summary>The PDB carries the text (EmbedAllSources, generated files, and SharpDbg's decompiled PDBs)</summary>
	Embedded,
	/// <summary>The PDB's Source Link map gives a URL</summary>
	SourceLink
}

/// <summary>The checksum a PDB records for a document's text</summary>
public sealed record DocumentChecksum(string Algorithm, byte[] Hash)
{
	public string HashHex => Convert.ToHexString(Hash).ToLowerInvariant();
}

/// <summary>Reads a document's text from a portable PDB: embedded, or the URL its Source Link map gives</summary>
public static class DocumentSources
{
	private static readonly Guid EmbeddedSourceKind = new("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
	private static readonly Guid SourceLinkKind = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
	private static readonly Guid Sha1 = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");
	private static readonly Guid Sha256 = new("8829d00f-11b8-4213-878b-770e8597ac16");

	public static DocumentHandle FindDocument(MetadataReader pdb, string documentPath)
	{
		foreach (var handle in pdb.Documents)
		{
			if (string.Equals(pdb.GetString(pdb.GetDocument(handle).Name), documentPath, StringComparison.Ordinal)) return handle;
		}
		return default;
	}

	public static byte[]? TryGetEmbeddedSource(MetadataReader pdb, DocumentHandle document)
	{
		foreach (var handle in pdb.GetCustomDebugInformation(document))
		{
			var information = pdb.GetCustomDebugInformation(handle);
			if (pdb.GetGuid(information.Kind) != EmbeddedSourceKind) continue;
			var blob = pdb.GetBlobBytes(information.Value);
			if (blob.Length < 4) return null;
			var format = BitConverter.ToInt32(blob, 0);
			// 0: not compressed; otherwise deflate, with the length of the text
			if (format is 0) return blob[4..];
			using var inflater = new DeflateStream(new MemoryStream(blob, 4, blob.Length - 4), CompressionMode.Decompress);
			var text = new byte[format];
			inflater.ReadExactly(text);
			return text;
		}
		return null;
	}

	public static SourceLinkMap? TryGetSourceLinkMap(MetadataReader pdb)
	{
		foreach (var handle in pdb.GetCustomDebugInformation(EntityHandle.ModuleDefinition))
		{
			var information = pdb.GetCustomDebugInformation(handle);
			if (pdb.GetGuid(information.Kind) != SourceLinkKind) continue;
			return SourceLinkMap.TryParse(Encoding.UTF8.GetString(pdb.GetBlobBytes(information.Value)));
		}
		return null;
	}

	public static DocumentChecksum? GetChecksum(MetadataReader pdb, DocumentHandle document)
	{
		var entry = pdb.GetDocument(document);
		if (entry.Hash.IsNil || entry.HashAlgorithm.IsNil) return null;
		var algorithm = pdb.GetGuid(entry.HashAlgorithm);
		var name = algorithm == Sha256 ? "SHA256" : algorithm == Sha1 ? "SHA1" : null;
		return name is null ? null : new DocumentChecksum(name, pdb.GetBlobBytes(entry.Hash));
	}

	/// <summary>
	/// The text as the PDB's checksum describes it: as given, or with its line ends made CRLF (a file built on Windows and fetched from
	/// a repository that stores LF), or null when neither matches. Without a checksum in the PDB the text is taken as it is
	/// </summary>
	public static byte[]? MatchChecksum(byte[] content, DocumentChecksum? checksum)
	{
		if (checksum is null || Hash(checksum.Algorithm, content).AsSpan().SequenceEqual(checksum.Hash)) return content;
		var crlf = ToCrLf(content);
		if (crlf is not null && Hash(checksum.Algorithm, crlf).AsSpan().SequenceEqual(checksum.Hash)) return crlf;
		return null;
	}

	public static byte[] Hash(string algorithm, byte[] content) => algorithm switch
	{
		"SHA256" => SHA256.HashData(content),
		"SHA1" => SHA1.HashData(content),
		_ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, null)
	};

	private static byte[]? ToCrLf(byte[] content)
	{
		if (content.AsSpan().IndexOf((byte)'\n') < 0) return null;
		var result = new List<byte>(content.Length + content.Length / 20);
		for (var i = 0; i < content.Length; i++)
		{
			if (content[i] == '\n' && (i == 0 || content[i - 1] != '\r')) result.Add((byte)'\r');
			result.Add(content[i]);
		}
		return result.ToArray();
	}

	/// <summary>The text for the editor: UTF-8 unless the bytes carry another byte order mark</summary>
	public static string Decode(byte[] content)
	{
		using var reader = new StreamReader(new MemoryStream(content), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
		return reader.ReadToEnd();
	}
}
