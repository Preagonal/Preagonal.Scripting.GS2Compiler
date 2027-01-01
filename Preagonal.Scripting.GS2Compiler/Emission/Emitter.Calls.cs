using System.Linq;
using System.Text;
using Preagonal.Scripting.GS2Compiler.ByteCode;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.BuiltInFunctions;
using static Preagonal.Scripting.GS2Compiler.Emission.ExpressionAnalysis;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal sealed partial class Emitter
{
	private void EmitCall(CallExpr call)
	{
		switch (call)
		{
			case { Name: "strtofloat", Args: [var value] } when grammar == ScriptGrammar.GS1:
				Emit(value);
				bytecode.Emit(Op.ConvToFloat);
				break;
			case { Name: "random" or "min" or "max" or "log" }:
				foreach (var argument in call.Args) EmitNumericArgument(argument);
				bytecode.Emit(BuiltInCalls[call.Name]);
				break;
			case var _ when BuiltInCalls.TryGetValue(call.Name, out var builtIn):
				foreach (var argument in grammar == ScriptGrammar.GS2 ? call.Args : call.Args.AsEnumerable().Reverse()) EmitNumericArgument(argument);
				bytecode.Emit(builtIn);
				break;
			case var _ when (grammar == ScriptGrammar.GS1 || call.Name != "pow") && NonReversedBuiltInCalls.TryGetValue(call.Name, out var builtIn):
				foreach (var argument in call.Args) EmitNumericArgument(argument);
				bytecode.Emit(builtIn);
				break;
			case { Name: "arraylen" or "sarraylen" }:
				EmitArrayLength(call);
				break;
			case { Name: "waitfor" }:
				EmitWaitFor(call);
				break;
			case { Name: "sleep" }:
				foreach (var argument in call.Args) EmitNumeric(argument);
				bytecode.Emit(Op.Sleep);
				break;
			case { Name: "setarray" }:
				if (call.Args.Count > 0) EmitObject(call.Args[0]);
				if (call.Args.Count > 1) EmitNumeric(call.Args[1]);
				bytecode.Emit(Op.SetArray);
				break;
			case { Name: "makevar" }:
				EmitMakeVariable(call);
				break;
			case { Name: "format" }:
				bytecode.Emit(Op.TypeArray);
				EmitReversed(call.Args);
				bytecode.Emit(Op.Format);
				break;
			default:
				EmitScriptCall(call);
				break;
		}
	}

	private void EmitNumericArgument(Expr argument)
	{
		Emit(argument);
		if (NeedsNumericConversion(argument) || grammar == ScriptGrammar.GS1 && argument is CastExpr { Type: "float" }) bytecode.Emit(Op.ConvToFloat);
	}

	private void EmitArrayLength(CallExpr call)
	{
		if (grammar == ScriptGrammar.GS2 && call.Name == "sarraylen")
			foreach (var argument in call.Args)
			{
				Emit(argument);
				bytecode.Emit(Op.ObjFromString);
				bytecode.Emit(Op.ConvToObject);
			}
		else
			for (var i = call.Args.Count - 1; i >= 0; --i)
				EmitObject(call.Args[i]);

		bytecode.Emit(Op.ObjSize);
	}

	private void EmitWaitFor(CallExpr call)
	{
		for (var i = 0; i < call.Args.Count; ++i)
		{
			if (i < 2) EmitText(call.Args[i]);
			else if (i == 2) EmitNumeric(call.Args[i]);
			else Emit(call.Args[i]);
		}

		bytecode.Emit(Op.WaitFor);
	}

	private void EmitMakeVariable(CallExpr call)
	{
		for (var i = call.Args.Count - 1; i >= 0; --i)
		{
			Emit(call.Args[i]);
			if (grammar == ScriptGrammar.GS1 || NeedsStringConversion(call.Args[i])) bytecode.Emit(Op.ConvToString);
		}

		bytecode.Emit(Op.MakeVar);
	}

	private void EmitScriptCall(CallExpr call)
	{
		if (call.Name == "join" && call.Args is [StringExpr joinedClass]) JoinedClasses.Add(joinedClass.Value);
		bytecode.Emit(Op.TypeArray);
		EmitReversed(call.Args);
		if (TryGetCachedRegister(new IdentifierExpr(call.Name), out var register)) EmitLoadRegister(register);
		else EmitVariable(call.Name);
		bytecode.Emit(Op.Call);
	}

	private void EmitChainedCall(ChainedCallExpr call)
	{
		bytecode.Emit(Op.TypeArray);
		EmitReversed(call.Args);
		Emit(call.Call);
		bytecode.Emit(Op.Call);
	}

	private void EmitDynamicMethodCall(DynamicMethodCallExpr call)
	{
		bytecode.Emit(Op.TypeArray);
		EmitReversed(call.Args);
		EmitMemberOwner(call.Object, true);
		if (NeedsObjectConversion(call.Object) || call.Object is ArrayIndexExpr || grammar == ScriptGrammar.GS2 && call.Object is IdentifierExpr { Name: "this" }) bytecode.Emit(Op.ConvToObject);
		_dynamicMethodName = grammar == ScriptGrammar.GS1 || call.Name is StringCastExpr;
		if (!TryEmitGs1NameCast(call.Name)) EmitDynamicMemberName(call.Name is StringCastExpr { Expression: BinaryExpr { Op: "@" } nameConcat } ? nameConcat : call.Name);
		_dynamicMethodName = false;
		if (grammar == ScriptGrammar.GS1 && NeedsStringConversion(call.Name) && call.Name is not BinaryExpr { Op: "@" }) bytecode.Emit(Op.ConvToString);
		bytecode.Emit(Op.MemberAccess);
		bytecode.Emit(Op.Call);
	}

	private void EmitMethodCall(MethodCallExpr call)
	{
		if (call.Name == "join" && call.Args is [StringExpr joinedClass]) JoinedClasses.Add(joinedClass.Value);
		if (TryEmitStringMethod(call) || TryEmitObjectMethod(call)) return;
		bytecode.Emit(Op.TypeArray);
		EmitReversed(call.Args);
		Emit(new MemberExpr(call.Object, call.Name));
		bytecode.Emit(Op.Call);
	}

	private bool TryEmitStringMethod(MethodCallExpr call)
	{
		switch (call)
		{
			case { Name: "lower" or "upper", Args.Count: 0 } when grammar == ScriptGrammar.GS2:
				bytecode.Emit(Op.TypeArray);
				EmitText(call.Object);
				EmitVariable(call.Name == "lower" ? "lowercase" : "uppercase");
				bytecode.Emit(Op.Call);
				return true;
			case { Name: "length", Args.Count: 0 }:
				EmitLength(call.Object);
				return true;
			case { Name: "substring" }:
				EmitSubstring(call);
				return true;
			case { Name: "pos" }:
				EmitSearch(call, Op.ObjPos);
				return true;
			case { Name: "positions" }:
				EmitSearch(call, Op.ObjPositions);
				return true;
			case { Name: "charat" }:
				Emit(call.Object);
				bytecode.Emit(Op.ConvToString);
				foreach (var argument in call.Args) EmitNumeric(argument);
				bytecode.Emit(Op.ObjCharAt);
				return true;
			case { Name: "starts" or "ends" }:
				Emit(call.Object);
				if (grammar == ScriptGrammar.GS2 || NeedsStringConversion(call.Object)) bytecode.Emit(Op.ConvToString);
				foreach (var argument in call.Args) EmitText(argument);
				bytecode.Emit(call.Name == "starts" ? Op.ObjStarts : Op.ObjEnds);
				return true;
			case { Name: "trim", Args.Count: 0 }:
				EmitText(call.Object);
				bytecode.Emit(Op.ObjTrim);
				return true;
			case { Name: "tokenize" }:
				EmitTokenize(call);
				return true;
			default:
				return false;
		}
	}

	private bool TryEmitObjectMethod(MethodCallExpr call)
	{
		switch (call)
		{
			case { Name: "size", Args.Count: 0 }:
				EmitObjectOrElement(call.Object);
				bytecode.Emit(Op.ObjSize);
				return true;
			case { Name: "type", Args.Count: 0 }:
				EmitObject(call.Object);
				bytecode.Emit(Op.ObjType);
				return true;
			case { Name: "indices", Args: [] }:
				Emit(call.Object);
				bytecode.Emit(Op.ObjIndices);
				return true;
			case { Name: "indices", Args: [var argument] }:
				EmitObject(call.Object);
				Emit(argument);
				bytecode.Emit(Op.ObjIndices);
				return true;
			case { Name: "link", Args.Count: 0 }:
				Emit(call.Object);
				if (grammar == ScriptGrammar.GS2 && NeedsObjectConversion(call.Object)) bytecode.Emit(Op.ConvToObject);
				bytecode.Emit(Op.ObjLink);
				return true;
			case { Name: "index" }:
				EmitObjectOrElement(call.Object);
				EmitAll(call.Args);
				bytecode.Emit(Op.ObjIndex);
				return true;
			case { Name: "subarray" }:
				EmitSubarray(call);
				return true;
			case { Name: "clear", Args.Count: 0 }:
				EmitObject(call.Object);
				bytecode.Emit(Op.ObjClear);
				return true;
			case { Name: "add" or "delete" }:
				EmitAddOrDelete(call);
				return true;
			case { Name: "insert" or "remove" or "replace" }:
				EmitListEdit(call);
				return true;
			default:
				return false;
		}
	}

	private void EmitLength(Expr target)
	{
		if (grammar == ScriptGrammar.GS2 && target is StringExpr literal)
		{
			EmitNativeNumber(Encoding.UTF8.GetByteCount(literal.Value));
			return;
		}

		Emit(target);
		bytecode.Emit(Op.ConvToString);
		bytecode.Emit(Op.ObjLength);
	}

	private void EmitSubstring(MethodCallExpr call)
	{
		Emit(call.Object);
		if (grammar == ScriptGrammar.GS1 || NeedsStringConversion(call.Object)) bytecode.Emit(Op.ConvToString);
		foreach (var argument in call.Args) EmitNumeric(argument);
		if (call.Args.Count == 1)
		{
			bytecode.Emit(Op.TypeNumber);
			bytecode.EmitDynamicNumber(-1);
		}

		bytecode.Emit(Op.ObjSubstr);
	}

	private void EmitSearch(MethodCallExpr call, Op search)
	{
		Emit(call.Object);
		bytecode.Emit(Op.ConvToString);
		foreach (var argument in call.Args) EmitText(argument);
		bytecode.Emit(search);
	}

	private void EmitTokenize(MethodCallExpr call)
	{
		Emit(call.Object);
		if (grammar == ScriptGrammar.GS2 || NeedsStringConversion(call.Object)) bytecode.Emit(Op.ConvToString);
		if (call.Args.Count == 0) EmitString(" ,");
		else EmitAll(call.Args);
		bytecode.Emit(Op.ObjTokenize);
	}

	private void EmitSubarray(MethodCallExpr call)
	{
		if (grammar == ScriptGrammar.GS2)
		{
			EmitObject(call.Object);
			foreach (var argument in call.Args) EmitNumeric(argument);
			if (call.Args.Count == 1) EmitNativeNumber(-1);
		}
		else
		{
			EmitReversed(call.Args);
			Emit(call.Object);
		}

		bytecode.Emit(Op.ObjSubarray);
	}

	private void EmitAddOrDelete(MethodCallExpr call)
	{
		Emit(call.Object);
		if (!(grammar == ScriptGrammar.GS1 && call.Object is DynamicVarExpr) && (NeedsObjectConversion(call.Object) || call.Object is ArrayIndexExpr)) bytecode.Emit(Op.ConvToObject);
		foreach (var argument in call.Args)
		{
			Emit(argument);
			if (grammar == ScriptGrammar.GS2 && call.Name == "delete" && NeedsNumericConversion(argument)) bytecode.Emit(Op.ConvToFloat);
		}

		bytecode.Emit(call.Name == "add" ? Op.ObjAddString : Op.ObjDeleteString);
	}

	private void EmitListEdit(MethodCallExpr call)
	{
		Emit(call.Object);
		if (!(grammar == ScriptGrammar.GS1 && call.Object is DynamicVarExpr) && NeedsObjectConversion(call.Object)) bytecode.Emit(Op.ConvToObject);
		EmitReversed(call.Args);
		if (grammar == ScriptGrammar.GS2 && call.Name is "insert" or "replace" && call.Args.Count > 0 && NeedsNumericConversion(call.Args[0])) bytecode.Emit(Op.ConvToFloat);
		bytecode.Emit(
			call.Name switch
			{
				"insert" => Op.ObjInsertString,
				"remove" => Op.ObjRemoveString,
				_        => Op.ObjReplaceString,
			}
		);
	}
}