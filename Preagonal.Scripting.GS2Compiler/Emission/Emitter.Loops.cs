using System;
using System.Collections.Generic;
using Preagonal.Scripting.GS2Compiler.ByteCode;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.ExpressionAnalysis;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal sealed partial class Emitter
{
	private void EmitFor(ForStmt statement)
	{
		if (statement.Init != null) EmitUnusedExpression(statement.Init);
		var       start                   = bytecode.OpIndex;
		List<int> conditionFailPatches    = [];
		List<int> conditionSuccessPatches = [];
		_conditionFailPatches.Push(conditionFailPatches);
		_conditionSuccessPatches.Push(conditionSuccessPatches);
		if (grammar == ScriptGrammar.GS1) Emit(statement.Condition, EmitOptions.Value with { CopyAssignmentTarget = IsAssignment(statement.Condition) });
		else if (UsesInlineForCondition(statement.Condition)) Emit(statement.Condition);
		else Emit(statement.Condition, EmitOptions.Control with { CopyAssignmentTarget = IsAssignment(statement.Condition) });
		_conditionSuccessPatches.Pop();
		_conditionFailPatches.Pop();
		if (!IsBooleanExpr(statement.Condition) && (NeedsNumericConversion(statement.Condition) || grammar == ScriptGrammar.GS2 && IsAssignment(statement.Condition))) bytecode.Emit(Opcode.ConvToFloat);
		PatchAll(conditionSuccessPatches, bytecode.OpIndex);
		bytecode.Emit(Opcode.If);
		var       breakLoc     = bytecode.EmitNumberOperandPlaceholder();
		List<int> breakPatches = [];
		_breakPatches.Push(breakPatches);
		List<int> continuePatches = [];
		_continuePatches.Push(continuePatches);
		if (statement.Label != null) _labeledLoops.Peek().Add(statement.Label, (breakPatches, []));
		bytecode.Emit(Opcode.CmdCall);
		EmitStatements(statement.Body);
		PatchAll(continuePatches, bytecode.OpIndex);
		if (statement.Label != null)
			PatchAll(_labeledLoops.Peek()[statement.Label].Continue, statement.Post == null ? start : bytecode.OpIndex);
		if (statement.Post != null) EmitUnusedExpression(statement.Post);
		bytecode.Emit(Opcode.SetIndex);
		bytecode.EmitDynamicNumber(start);
		_continuePatches.Pop();
		_breakPatches.Pop();
		if (statement.Label != null) _labeledLoops.Peek().Remove(statement.Label);
		bytecode.PatchShort(breakLoc, bytecode.OpIndex);
		PatchAll(breakPatches, bytecode.OpIndex);
		PatchAll(conditionFailPatches, bytecode.OpIndex);
	}

	private void EmitForEach(ForEachStmt statement)
	{
		Emit(statement.Name);
		if (grammar == ScriptGrammar.GS2 && statement.Name is MemberExpr { Object: IdentifierExpr { Name: "temp" } } loopName && _cachedVariables.TryPeek(out var cache) && cache.TryGetValue(loopName, out var register))
			cache[new IdentifierExpr(loopName.Name)] = register;
		Emit(statement.Source);
		bytecode.Emit(Opcode.ConvToObject);
		bytecode.Emit(Opcode.TypeNumber);
		bytecode.EmitDynamicNumber(0);
		var start = bytecode.OpIndex;
		bytecode.Emit(Opcode.Foreach);
		var       breakLoc     = bytecode.EmitNumberOperandPlaceholder();
		List<int> breakPatches = [];
		_breakPatches.Push(breakPatches);
		List<int> continuePatches = [];
		_continuePatches.Push(continuePatches);
		if (statement.Label != null) _labeledLoops.Peek().Add(statement.Label, (breakPatches, continuePatches));
		bytecode.Emit(Opcode.CmdCall);
		EmitStatements(statement.Body);
		PatchAll(continuePatches, bytecode.OpIndex);
		bytecode.Emit(Opcode.Inc);
		bytecode.Emit(Opcode.SetIndex);
		bytecode.EmitDynamicNumber(start);
		_continuePatches.Pop();
		_breakPatches.Pop();
		if (statement.Label != null) _labeledLoops.Peek().Remove(statement.Label);
		bytecode.PatchShort(breakLoc, bytecode.OpIndex);
		PatchAll(breakPatches, bytecode.OpIndex);
		bytecode.Emit(Opcode.IndexDec);
		if (grammar == ScriptGrammar.GS2)
		{
			bytecode.Emit(Opcode.IndexDec);
			bytecode.Emit(Opcode.IndexDec);
		}
	}

	private void EmitWhile(WhileStmt statement)
	{
		var       start                   = bytecode.OpIndex;
		List<int> conditionFailPatches    = [];
		List<int> conditionSuccessPatches = [];
		_conditionFailPatches.Push(conditionFailPatches);
		_conditionSuccessPatches.Push(conditionSuccessPatches);
		Emit(statement.Condition, EmitOptions.Control);
		_conditionSuccessPatches.Pop();
		_conditionFailPatches.Pop();
		if (!IsBooleanExpr(statement.Condition) && NeedsNumericConversion(statement.Condition)) bytecode.Emit(Opcode.ConvToFloat);
		PatchAll(conditionSuccessPatches, bytecode.OpIndex);
		List<int> breakPatches = [];
		_breakPatches.Push(breakPatches);
		List<int> continuePatches = [];
		_continuePatches.Push(continuePatches);
		if (statement.Label != null) _labeledLoops.Peek().Add(statement.Label, (breakPatches, []));
		bytecode.Emit(Opcode.If);
		var breakLoc = bytecode.EmitNumberOperandPlaceholder();
		breakPatches.Add(breakLoc);
		bytecode.Emit(Opcode.CmdCall);
		EmitStatements(statement.Body);
		PatchAll(continuePatches, bytecode.OpIndex);
		if (statement.Label != null)
			PatchAll(_labeledLoops.Peek()[statement.Label].Continue, start);
		bytecode.Emit(Opcode.SetIndex);
		bytecode.EmitNumberOperand(start);
		_continuePatches.Pop();
		_breakPatches.Pop();
		if (statement.Label != null) _labeledLoops.Peek().Remove(statement.Label);
		PatchAll(breakPatches, bytecode.OpIndex);
		PatchAll(conditionFailPatches, bytecode.OpIndex);
	}

	private void EmitBreak(string? label)
	{
		if (label != null)
		{
			if (!_labeledLoops.Peek().TryGetValue(label, out var loop)) throw new InvalidOperationException($"break to undefined loop label '{label}'");
			bytecode.Emit(Opcode.SetIndex);
			loop.Break.Add(bytecode.EmitNumberOperandPlaceholder());
			return;
		}

		if (_breakPatches.Count == 0) return;
		bytecode.Emit(Opcode.SetIndex);
		_breakPatches.Peek().Add(bytecode.EmitNumberOperandPlaceholder());
	}

	private void EmitContinue(string? label)
	{
		if (label != null)
		{
			if (!_labeledLoops.Peek().TryGetValue(label, out var loop)) throw new InvalidOperationException($"continue to undefined loop label '{label}'");
			bytecode.Emit(Opcode.SetIndex);
			loop.Continue.Add(bytecode.EmitNumberOperandPlaceholder());
			return;
		}

		if (_continuePatches.Count == 0) return;
		bytecode.Emit(Opcode.SetIndex);
		_continuePatches.Peek().Add(bytecode.EmitNumberOperandPlaceholder());
	}
}