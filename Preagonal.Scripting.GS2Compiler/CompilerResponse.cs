using System.Diagnostics.CodeAnalysis;

namespace Preagonal.Scripting.GS2Compiler;

/// <summary>The result of compiling a script.</summary>
[SuppressMessage("Design", "CA1051:Do not declare visible instance fields", Justification = "Changing the public fields to properties would break callers.")]
public struct CompilerResponse
{
	public bool     Success;
	public string?  ErrMsg;
	public byte[]   ByteCode;
	public string[] JoinedClasses;
}