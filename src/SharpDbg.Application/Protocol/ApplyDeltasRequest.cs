using System.Text.Json.Serialization;
using SharpDbg.DapProtocol;

namespace SharpDbg.Application.Protocol;

/// <summary>
/// SharpDbg-specific request that applies Edit and Continue / Hot Reload deltas to the debuggee, announced by the
/// <c>supportsHotReload</c> capability. The deltas come from a compiler's EnC service, e.g. Roslyn's as <c>dotnet watch</c> and
/// Visual Studio use it. The debuggee must be a Debug build launched with <c>"hotReload": true</c>, which starts it with
/// <c>DOTNET_MODIFIABLE_ASSEMBLIES=debug</c>: the runtime lets a debugger update only the modules it loaded with that set
/// </summary>
public sealed record ApplyDeltasArguments : IDapRequest<ApplyDeltasResponse>, IDapNamedMessage
{
	public const string CommandName = "applyDeltas";
	static string IDapNamedMessage.MessageName => CommandName;
	string IDapRequest.Command => CommandName;

	/// <summary>One update per changed module, applied in order</summary>
	[JsonPropertyName("updates")]
	public required IReadOnlyList<ModuleUpdate> Updates { get; init; }
}

/// <summary>The deltas for one module, as the compiler emitted them. The bytes are base64 in JSON</summary>
public sealed record ModuleUpdate
{
	/// <summary>The MVID of the module as built, which its updates do not change</summary>
	[JsonPropertyName("moduleId")]
	public required Guid ModuleId { get; init; }

	[JsonPropertyName("metadataDelta")]
	public required byte[] MetadataDelta { get; init; }

	[JsonPropertyName("ilDelta")]
	public required byte[] IlDelta { get; init; }

	/// <summary>The portable PDB delta, with the debug information of the methods the update compiled again</summary>
	[JsonPropertyName("pdbDelta")]
	public byte[]? PdbDelta { get; init; }

	/// <summary>
	/// The lines the update moved in methods it did not compile again, per document, as Roslyn's EnC service gives them
	/// (<c>ManagedHotReloadUpdate.SequencePoints</c>)
	/// </summary>
	[JsonPropertyName("sequencePoints")]
	public IReadOnlyList<DocumentLineUpdates>? SequencePoints { get; init; }
}

/// <summary>Roslyn's <c>SequencePointUpdates</c></summary>
public sealed record DocumentLineUpdates
{
	/// <summary>The document's name in the PDB</summary>
	[JsonPropertyName("fileName")]
	public required string FileName { get; init; }

	[JsonPropertyName("lineUpdates")]
	public required IReadOnlyList<LineUpdate> LineUpdates { get; init; }
}

/// <summary>
/// Roslyn's <c>SourceLineUpdate</c>, 0-based: the code on <see cref="OldLine"/>, and on the lines after it up to the next update's
/// <see cref="OldLine"/>, is now on <see cref="NewLine"/> and the lines after it
/// </summary>
public sealed record LineUpdate
{
	[JsonPropertyName("oldLine")]
	public required int OldLine { get; init; }

	[JsonPropertyName("newLine")]
	public required int NewLine { get; init; }
}

public sealed record ApplyDeltasResponse;
