using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// A sequence point of one version of a method. Its lines are where the code is now: moved by the line updates of the Edit and
/// Continue updates applied after that version was compiled. <see cref="Document"/> is the module's document, whichever PDB
/// (the module's or a delta) the sequence point came from
/// </summary>
public readonly record struct SourceSequencePoint(int Offset, DocumentHandle Document, int StartLine, int StartColumn, int EndLine, int EndColumn)
{
	public bool IsHidden => StartLine == SequencePoint.HiddenLine;
}

/// <summary>
/// Roslyn's <c>SourceLineUpdate</c>: the code on the 0-based line <paramref name="OldLine"/>, and on the lines after it up to the next
/// update's <see cref="OldLine"/>, is now <c>NewLine - OldLine</c> lines further down. An update that moves nothing ends a moved range
/// </summary>
public readonly record struct SourceLineUpdate(int OldLine, int NewLine);

/// <summary>
/// Roslyn's <c>SequencePointUpdates</c>: the lines that moved in a document without their methods being compiled again, e.g. the
/// methods below a line added to another method. <paramref name="FileName"/> is the document's name in the PDB
/// </summary>
public sealed record SequencePointUpdates(string FileName, IReadOnlyList<SourceLineUpdate> LineUpdates);

/// <summary>
/// Edit and Continue: the portable PDB deltas of the updates applied to the module and the lines they moved. A method's debug
/// information comes from the PDB of its version, which ICorDebug numbers by the module's updates: 1 is the method as built, and
/// a method updated by the module's n-th update is version n + 1. A lookup without a version gets the newest, which new calls run
/// </summary>
/// <remarks>
/// A PDB delta (Roslyn's <c>EmitDifference</c>) is a portable PDB of its own: its own heaps and Document table, and one
/// MethodDebugInformation row per updated method, whose method is the one its EncMap entry names, in the same order
/// </remarks>
public partial class ModuleMetadataReader
{
	/// <summary>The version of a method that new calls run</summary>
	public const int LatestVersion = int.MaxValue;

	private sealed record MethodUpdate(int Generation, MetadataReader Reader, MethodDefinitionHandle Handle);
	private sealed record LineUpdates(int Generation, string DocumentName, ImmutableArray<SourceLineUpdate> Updates);

	// The number of updates applied, i.e. the generation of the newest. The module as built is generation 0
	private int _generation;
	private readonly List<MetadataReaderProvider> _pdbDeltaProviders = [];
	// The methods updated by a PDB delta: their debug information per generation, oldest first
	private readonly Dictionary<int, List<MethodUpdate>> _methodUpdates = [];
	// The documents only the deltas name, after the module's own
	private readonly List<string> _addedDocumentNames = [];
	private readonly List<LineUpdates> _lineUpdates = [];
	private Dictionary<string, DocumentHandle>? _documentsByName;

	/// <summary>
	/// Records an Edit and Continue update applied to the module: the debug information of the methods it compiled again, from the
	/// portable PDB delta, and the lines it moved in other methods
	/// </summary>
	/// <returns>The tokens of the methods the PDB delta has debug information for</returns>
	public IReadOnlyList<int> ApplyUpdate(byte[] pdbDelta, IReadOnlyList<SequencePointUpdates> sequencePointUpdates)
	{
		var generation = ++_generation;
		_sequencePointsByDocument = null;
		foreach (var document in sequencePointUpdates)
		{
			var updates = document.LineUpdates.OrderBy(update => update.OldLine).ToImmutableArray();
			if (updates.Length > 0) _lineUpdates.Add(new LineUpdates(generation, document.FileName, updates));
		}
		if (pdbDelta.Length is 0 || _pdbMetadataReader is null) return [];

		var provider = MetadataReaderProvider.FromPortablePdbImage(pdbDelta.ToImmutableArray());
		_pdbDeltaProviders.Add(provider);
		var reader = provider.GetMetadataReader();
		foreach (var handle in reader.Documents)
		{
			var name = reader.GetString(reader.GetDocument(handle).Name);
			if (GetDocumentsByName().ContainsKey(name)) continue;
			_addedDocumentNames.Add(name);
			_documentsByName![name] = MetadataTokens.DocumentHandle(_pdbMetadataReader.Documents.Count + _addedDocumentNames.Count);
		}
		var updatedMethods = new List<int>();
		var row = 0;
		foreach (var entry in reader.GetEditAndContinueMapEntries())
		{
			if (entry.Kind is not HandleKind.MethodDebugInformation) continue;
			row++;
			var methodToken = MetadataTokens.GetToken(((MethodDebugInformationHandle)entry).ToDefinitionHandle());
			if (_methodUpdates.TryGetValue(methodToken, out var versions) is false) _methodUpdates[methodToken] = versions = [];
			versions.Add(new MethodUpdate(generation, reader, MetadataTokens.MethodDefinitionHandle(row)));
			updatedMethods.Add(methodToken);
		}
		return updatedMethods;
	}

	/// <summary>
	/// The PDB that has the debug information of the method's version, and the method's handle in it
	/// </summary>
	private (MetadataReader Reader, MethodDefinitionHandle Handle, int Generation)? GetMethodVersion(int methodToken, int version)
	{
		if (_pdbMetadataReader is null) return null;
		if (_methodUpdates.TryGetValue(methodToken, out var updates))
		{
			for (var index = updates.Count - 1; index >= 0; index--)
			{
				if (updates[index].Generation < version) return (updates[index].Reader, updates[index].Handle, updates[index].Generation);
			}
		}
		var handle = MetadataTokens.MethodDefinitionHandle(methodToken);
		// A method the deltas added has no version before its first update
		if (MetadataTokens.GetRowNumber(handle) > _pdbMetadataReader.MethodDebugInformation.Count) return null;
		return (_pdbMetadataReader, handle, 0);
	}

	/// <summary>
	/// The sequence points of the method's version, in IL offset order, with their lines moved to where the code is now
	/// </summary>
	private IEnumerable<SourceSequencePoint> GetSequencePoints(int methodToken, int version = LatestVersion)
	{
		if (GetMethodVersion(methodToken, version) is not var (reader, handle, generation)) yield break;
		var debugInformation = reader.GetMethodDebugInformation(handle);
		if (debugInformation.SequencePointsBlob.IsNil) yield break;
		var isModulePdb = ReferenceEquals(reader, _pdbMetadataReader);
		// The document's name is only needed to move lines, or to find the module's document for a delta's
		var needsDocumentName = isModulePdb is false || _lineUpdates.Count > 0;
		var documentName = (string?)null;
		var documentHandle = default(DocumentHandle);
		foreach (var sequencePoint in debugInformation.GetSequencePoints())
		{
			var document = sequencePoint.Document.IsNil ? debugInformation.Document : sequencePoint.Document;
			if (needsDocumentName && document != documentHandle)
			{
				documentHandle = document;
				documentName = reader.GetString(reader.GetDocument(document).Name);
			}
			var moduleDocument = isModulePdb ? document : GetDocumentsByName()[documentName!];
			if (sequencePoint.IsHidden || _lineUpdates.Count is 0)
			{
				yield return new SourceSequencePoint(sequencePoint.Offset, moduleDocument, sequencePoint.StartLine, sequencePoint.StartColumn, sequencePoint.EndLine, sequencePoint.EndColumn);
				continue;
			}
			var lineDelta = GetLineDelta(documentName!, sequencePoint.StartLine, generation);
			yield return new SourceSequencePoint(sequencePoint.Offset, moduleDocument, sequencePoint.StartLine + lineDelta, sequencePoint.StartColumn,
				sequencePoint.EndLine + lineDelta, sequencePoint.EndColumn);
		}
	}

	/// <summary>
	/// How far the updates after <paramref name="generation"/> moved the code on the 1-based <paramref name="line"/>, one after the other
	/// </summary>
	private int GetLineDelta(string documentName, int line, int generation)
	{
		var movedLine = line - 1; // Roslyn's lines are 0-based
		foreach (var lineUpdates in _lineUpdates)
		{
			if (lineUpdates.Generation <= generation || lineUpdates.DocumentName != documentName) continue;
			var applying = (SourceLineUpdate?)null;
			foreach (var update in lineUpdates.Updates)
			{
				if (update.OldLine > movedLine) break;
				applying = update;
			}
			if (applying is { } moved) movedLine += moved.NewLine - moved.OldLine;
		}
		return movedLine + 1 - line;
	}

	/// <summary>The local scopes of the method's version, in the PDB they are read from</summary>
	private (MetadataReader Reader, LocalScopeHandleCollection Scopes)? GetLocalScopes(int methodToken, int version)
	{
		if (GetMethodVersion(methodToken, version) is not var (reader, handle, _)) return null;
		return (reader, reader.GetLocalScopes(handle));
	}

	/// <summary>The module's documents, those only the deltas name included, by their name in the PDB</summary>
	private Dictionary<string, DocumentHandle> GetDocumentsByName()
	{
		if (_documentsByName is { } cached) return cached;
		var result = new Dictionary<string, DocumentHandle>(StringComparer.Ordinal);
		if (_pdbMetadataReader is { } reader)
		{
			foreach (var handle in reader.Documents) result.TryAdd(reader.GetString(reader.GetDocument(handle).Name), handle);
		}
		return _documentsByName = result;
	}

	/// <summary>The module's documents, those only the deltas name included</summary>
	private IEnumerable<(DocumentHandle Handle, string Name)> GetDocuments()
	{
		if (_pdbMetadataReader is not { } reader) yield break;
		foreach (var handle in reader.Documents) yield return (handle, reader.GetString(reader.GetDocument(handle).Name));
		for (var index = 0; index < _addedDocumentNames.Count; index++)
		{
			yield return (MetadataTokens.DocumentHandle(reader.Documents.Count + index + 1), _addedDocumentNames[index]);
		}
	}

	private string GetDocumentName(DocumentHandle handle)
	{
		var reader = _pdbMetadataReader!;
		var row = MetadataTokens.GetRowNumber(handle);
		return row <= reader.Documents.Count ? reader.GetString(reader.GetDocument(handle).Name) : _addedDocumentNames[row - reader.Documents.Count - 1];
	}

	/// <summary>The tokens of the methods with debug information, those the deltas added included</summary>
	private IEnumerable<int> GetMethodsWithDebugInformation()
	{
		if (_pdbMetadataReader is not { } reader) yield break;
		foreach (var handle in reader.MethodDebugInformation) yield return MetadataTokens.GetToken(handle.ToDefinitionHandle());
		var baselineMethods = reader.MethodDebugInformation.Count;
		foreach (var methodToken in _methodUpdates.Keys)
		{
			if (MetadataTokens.GetRowNumber(MetadataTokens.MethodDefinitionHandle(methodToken)) > baselineMethods) yield return methodToken;
		}
	}

	private void DisposeEditAndContinue()
	{
		foreach (var provider in _pdbDeltaProviders) provider.Dispose();
	}
}

public static class EditAndContinueExtensions
{
	/// <summary>
	/// The Edit and Continue version of the function: 1 as built, else the number of the module's update that compiled it again.
	/// The function of a frame is the version the frame runs
	/// </summary>
	public static int GetEnCVersion(this ICorDebugFunction function) =>
		function is ICorDebugFunction2 function2 && function2.TryGetVersionNumber(out var version) is Cor.S_OK ? (int)version : 1;
}
