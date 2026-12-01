using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ModuleMetadataReader
{
	// Built on the first goto lookup, as decoding every method's sequence points per request is slow for a large module
	private Dictionary<(DocumentHandle Document, int StartLine), List<(int MethodToken, SequencePoint SequencePoint)>>? _sequencePointsByLine;

	/// The sequence point starting on the line that covers the column, the innermost if several do, else the first after the column.
	/// Without a column, the line's first sequence point. Null when the line has no code at or after the column
	public ResolvedBreakpoint? FindGotoTarget(SourceDocumentMatch document, int line, int? column)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return null;
		if (GetSequencePointsByLine(reader).TryGetValue((document.Handle, line), out var sequencePoints) is false) return null;

		ResolvedBreakpoint? covering = null;
		ResolvedBreakpoint? after = null;
		foreach (var (token, sp) in sequencePoints)
		{
			var target = new ResolvedBreakpoint(token, sp.Offset, sp.StartLine, sp.EndLine, sp.StartColumn, sp.EndColumn, reader.GetString(reader.GetDocument(document.Handle).Name));
			// The end column is exclusive
			var endsAfterColumn = column is null || sp.EndLine > line || sp.EndColumn > column;
			if (column is not null && sp.StartColumn <= column && endsAfterColumn)
			{
				if (covering is null || sp.StartColumn > covering.StartColumn) covering = target;
			}
			else if (endsAfterColumn && (after is null || sp.StartColumn < after.StartColumn))
			{
				after = target;
			}
		}
		return covering ?? after;
	}

	private Dictionary<(DocumentHandle Document, int StartLine), List<(int MethodToken, SequencePoint SequencePoint)>> GetSequencePointsByLine(MetadataReader reader)
	{
		if (_sequencePointsByLine is { } cached) return cached;
		var index = new Dictionary<(DocumentHandle Document, int StartLine), List<(int MethodToken, SequencePoint SequencePoint)>>();
		foreach (var handle in reader.MethodDebugInformation)
		{
			var info = reader.GetMethodDebugInformation(handle);
			if (info.SequencePointsBlob.IsNil) continue;
			var token = MetadataTokens.GetToken(handle.ToDefinitionHandle());
			foreach (var sp in info.GetSequencePoints())
			{
				if (sp.IsHidden) continue;
				var key = (sp.Document.IsNil ? info.Document : sp.Document, sp.StartLine);
				if (index.TryGetValue(key, out var list) is false) index[key] = list = [];
				list.Add((token, sp));
			}
		}
		return _sequencePointsByLine = index;
	}
}
