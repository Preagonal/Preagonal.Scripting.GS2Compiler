using System.Diagnostics.CodeAnalysis;

namespace Preagonal.Scripting.GS2Compiler;

/// <summary>Compiles GS1 and GS2 scripts to bytecode.</summary>
[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Renaming the public entry point would break callers.")]
public static class Interface
{
	public static CompilerResponse CompileCode(string? code, string? type = "weapon", string? name = "npc", bool withHeader = true, ScriptGrammar grammar = ScriptGrammar.GS2) =>
		ScriptCompiler.Compile(code ?? string.Empty, type ?? "weapon", name ?? "npc", withHeader, grammar);
}