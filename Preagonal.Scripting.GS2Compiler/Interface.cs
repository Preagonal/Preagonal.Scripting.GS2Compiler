namespace Preagonal.Scripting.GS2Compiler;

public static class Interface
{
	public static CompilerResponse CompileCode(string? code, string? type = "weapon", string? name = "npc", bool withHeader = true, ScriptGrammar grammar = ScriptGrammar.GS2) =>
		ScriptCompiler.Compile(code ?? string.Empty, type ?? "weapon", name ?? "npc", withHeader, grammar);
}