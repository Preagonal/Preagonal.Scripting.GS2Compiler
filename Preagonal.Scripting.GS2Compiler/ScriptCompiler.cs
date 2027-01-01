using System.Linq;
using Preagonal.Scripting.GS2Compiler.ByteCode;
using Preagonal.Scripting.GS2Compiler.Emission;
using Preagonal.Scripting.GS2Compiler.Parsing;
using Preagonal.Scripting.GSAst;

namespace Preagonal.Scripting.GS2Compiler;

internal static class ScriptCompiler
{
	public static CompilerResponse Compile(string code, string type, string name, bool withHeader, ScriptGrammar grammar)
	{
		var parseResult = grammar == ScriptGrammar.GS1 ? AntlrGs1Parser.Parse(code) : AntlrGs2Parser.Parse(code);
		if (parseResult.ErrorMessage != null || parseResult.Program == null) return new() { Success = false, ErrMsg = parseResult.ErrorMessage ?? "malformed input\n", ByteCode = [], JoinedClasses = [] };
		var program  = parseResult.Program;
		var bytecode = new BytecodeWriter(program.Gs1EventFlags, grammar);
		var emitter  = new Emitter(bytecode, program.Constants, program.Enums, grammar);
		foreach (var item in program.Items)
		{
			if (item is FunctionItem function) emitter.EmitFunction(function.Function);
			else if (item is StatementItem statement)
			{
				bytecode.PatchPrejumps();
				emitter.EmitStatement(statement.Statement);
			}
		}

		var result = bytecode.ToArray();
		return new() { Success = true, ErrMsg = null, ByteCode = withHeader ? Header.Wrap(result, type, name) : result, JoinedClasses = [.. emitter.JoinedClasses] };
	}
}