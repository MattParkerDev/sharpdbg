using System.Diagnostics;
using ICorDebugSharp;

namespace SharpDbg.Infrastructure.Debugger;

/// <summary>
/// Tracks information about a loaded module including its symbol reader
/// </summary>
public class ModuleInfo : IDisposable
{
	/// <summary>
	/// The ICorDebugModule for this module
	/// </summary>
	public ICorDebugModule Module { get; }

	/// <summary>
	/// Full path to the module on disk (if available)
	/// </summary>
	public string ModulePath { get; }

	/// <summary>
	/// Module name (typically the filename without path)
	/// </summary>
	public string ModuleName { get; }

	/// <summary>
	/// Symbol reader for this module (null if no PDB available)
	/// </summary>
	public ModuleMetadataReader MetadataReader { get; }
	public bool SymbolsFromDecompiled { get; set; }

	/// <summary>
	/// Base address of the module in memory
	/// </summary>
	public CORDB_ADDRESS BaseAddress { get; }
	public bool IsUserCode { get; }
	// User code is recognised by its optimizations being disabled
	public bool IsOptimized => IsUserCode is false;
	/// <summary>
	/// Unique for the session, increasing in load order
	/// </summary>
	public int Id { get; }
	public string? Version { get; }

	public ModuleInfo(int id, ICorDebugModule module, string modulePath, ModuleMetadataReader metadataReader, bool isUserCode)
	{
		Id = id;
		Version = ReadFileVersion(modulePath);
		Module = module;
		ModulePath = modulePath;
		IsUserCode = isUserCode;
		ModuleName = Path.GetFileName(modulePath);
		MetadataReader = metadataReader;
		BaseAddress = module.BaseAddress;
	}

	/// <summary>
	/// Check if this module contains the given source file
	/// </summary>
	public bool ContainsSourceFile(string sourceFilePath)
	{
		if (MetadataReader.HasSymbols is false)
			return false;

		var normalizedPath = sourceFilePath.Replace('\\', '/');
		var fileName = Path.GetFileName(normalizedPath);

		foreach (var docPath in MetadataReader.GetSourceFiles())
		{
			var normalizedDocPath = docPath.Replace('\\', '/');

			// Try exact match
			if (string.Equals(normalizedPath, normalizedDocPath, StringComparison.OrdinalIgnoreCase))
				return true;

			// Try filename match
			var docFileName = Path.GetFileName(normalizedDocPath);
			if (string.Equals(fileName, docFileName, StringComparison.OrdinalIgnoreCase))
				return true;
		}

		return false;
	}

	private static string? ReadFileVersion(string modulePath)
	{
		if (File.Exists(modulePath) is false) return null;
		try
		{
			var info = FileVersionInfo.GetVersionInfo(modulePath);
			return $"{info.FileMajorPart}.{info.FileMinorPart:00}.{info.FileBuildPart}.{info.FilePrivatePart}";
		}
		catch
		{
			return null;
		}
	}

	public void Dispose()
	{
		MetadataReader.Dispose();
	}
}
