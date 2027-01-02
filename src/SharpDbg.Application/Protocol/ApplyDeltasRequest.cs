using System.Text.Json.Serialization;
using SharpDbg.DapProtocol;

namespace SharpDbg.Application.Protocol;

/// <summary>
/// SharpDbg-specific request that applies Edit and Continue / Hot Reload deltas to the debuggee, announced by the
/// <c>supportsHotReload</c> capability. The deltas come from a compiler's EnC service, e.g. Roslyn's as <c>dotnet watch</c> and
/// Visual Studio use it. The debuggee must be a Debug build launched with <c>"hotReload": true</c>, which starts it with
/// <c>DOTNET_MODIFIABLE_ASSEMBLIES=debug</c>: the runtime lets a debugger update only the modules it loaded with that set.
/// After the update the debuggee's <c>[MetadataUpdateHandler]</c>s run, as <c>dotnet watch</c> runs them (see ManagedDebugger_MetadataUpdateHandlers)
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

	/// <summary>The portable PDB delta</summary>
	[JsonPropertyName("pdbDelta")]
	public byte[]? PdbDelta { get; init; }

	/// <summary>
	/// The TypeDef tokens of the types the update changed, as Roslyn's EnC service gives them (<c>ManagedHotReloadUpdate.UpdatedTypes</c>):
	/// the debuggee's <c>[MetadataUpdateHandler]</c>s get them as <c>Type[]</c>
	/// </summary>
	[JsonPropertyName("updatedTypes")]
	public IReadOnlyList<int>? UpdatedTypes { get; init; }
}

public sealed record ApplyDeltasResponse;
