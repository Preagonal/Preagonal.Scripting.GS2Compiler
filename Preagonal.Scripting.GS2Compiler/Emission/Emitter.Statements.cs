using System;
using System.Collections.Generic;
using Preagonal.Scripting.GS2Compiler.ByteCode;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.BuiltInFunctions;
using static Preagonal.Scripting.GS2Compiler.Emission.ExpressionAnalysis;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal sealed partial class Emitter
{
	public void EmitStatement(Stmt statement)
	{
		switch (statement)
		{
			case ExprStmt expressionStatement:
				EmitExpressionStatement(expressionStatement.Expression);
				break;
			case ReturnStmt returnStatement:
				Emit(returnStatement.Expression);
				bytecode.Emit(Opcode.Ret);
				break;
			case IfStmt ifStatement:
				EmitIf(ifStatement);
				break;
			case ForStmt forStatement:
				EmitFor(forStatement);
				break;
			case ForEachStmt forEachStatement:
				EmitForEach(forEachStatement);
				break;
			case WhileStmt whileStatement:
				EmitWhile(whileStatement);
				break;
			case WithStmt withStatement:
				EmitWith(withStatement);
				break;
			case SwitchStmt switchStatement:
				EmitSwitch(switchStatement);
				break;
			case BreakStmt breakStatement:
				EmitBreak(breakStatement.Label);
				break;
			case ContinueStmt continueStatement:
				EmitContinue(continueStatement.Label);
				break;
			case GotoStmt gotoStatement:
				EmitGoto(gotoStatement);
				break;
			case LabelStmt labelStatement:
				EmitLabel(labelStatement);
				break;
			case InlineStmt inlineStatement:
				EmitStatement(inlineStatement.Statement);
				break;
			case BlockStmt blockStatement:
				EmitStatements(blockStatement.Body);
				break;
			case NewStmt newStatement:
				EmitNewStatement(newStatement);
				break;
		}
	}

	private void EmitStatements(List<Stmt> statements)
	{
		foreach (var statement in statements) EmitStatement(statement);
	}

	private void EmitExpressionStatement(Expr expression)
	{
		if (grammar == ScriptGrammar.GS2 && IsUnusedInlineExpression(expression)) return;
		EmitUnusedExpression(expression);
		if (LeavesCallResult(expression)) bytecode.Emit(Opcode.IndexDec);
	}

	private void EmitUnusedExpression(Expr expression) => Emit(expression, EmitOptions.Value with { PreservePostfixValue = false });

	private static bool LeavesCallResult(Expr expression) =>
		expression switch
		{
			CallExpr call         => !NonReturningBuiltInCalls.Contains(call.Name),
			MethodCallExpr call   => !NonReturningMethodCalls.Contains(call.Name),
			DynamicMethodCallExpr => true,
			_                     => false,
		};

	private void PatchAll(List<int> patches, int target)
	{
		foreach (var patch in patches) bytecode.PatchShort(patch, target);
	}

	private void EmitIf(IfStmt statement)
	{
		if (grammar == ScriptGrammar.GS2 && statement.Condition is BoolExpr && statement.ThenBody.Count == 0 && statement.ElseBody.Count == 0) return;
		if (statement.ThenBody.Count == 0 && statement.ElseBody.Count == 0)
		{
			Emit(statement.Condition, EmitOptions.Operand);
			bytecode.Emit(Opcode.IndexDec);
			return;
		}

		List<int> conditionFailPatches    = [];
		List<int> conditionSuccessPatches = [];
		_conditionFailPatches.Push(conditionFailPatches);
		_conditionSuccessPatches.Push(conditionSuccessPatches);
		if (UsesInlineForCondition(statement.Condition)) Emit(statement.Condition);
		else Emit(statement.Condition, EmitOptions.Control);
		_conditionSuccessPatches.Pop();
		_conditionFailPatches.Pop();
		if (!IsBooleanExpr(statement.Condition) && (NeedsNumericConversion(statement.Condition) || grammar == ScriptGrammar.GS1 && statement.Condition is TernaryExpr)) bytecode.Emit(Opcode.ConvToFloat);
		PatchAll(conditionSuccessPatches, bytecode.OpIndex);
		bytecode.Emit(Opcode.If);
		var failLoc = bytecode.EmitNumberOperandPlaceholder();
		EmitStatements(statement.ThenBody);
		var hasElse    = statement.HasElse && (grammar == ScriptGrammar.GS2 || statement.ElseBody.Count > 0);
		var failTarget = bytecode.OpIndex + (hasElse ? 1 : 0);
		bytecode.PatchShort(failLoc, failTarget);
		PatchAll(conditionFailPatches, failTarget);
		if (hasElse)
		{
			bytecode.Emit(Opcode.SetIndex);
			var exitLoc = bytecode.EmitNumberOperandPlaceholder();
			EmitStatements(statement.ElseBody);
			bytecode.PatchShort(exitLoc, bytecode.OpIndex);
		}
	}

	private void EmitWith(WithStmt statement)
	{
		if (grammar == ScriptGrammar.GS2 && _cachedVariables.Count > 0)
		{
			var cache = _cachedVariables.Pop();
			try
			{
				EmitWith(statement);
			}
			finally
			{
				_cachedVariables.Push(cache);
			}

			return;
		}

		Emit(statement.Target);
		bytecode.Emit(Opcode.ConvToObject);
		bytecode.Emit(Opcode.With);
		var exitLoc = bytecode.EmitNumberOperandPlaceholder();
		EmitStatements(statement.Body);
		bytecode.Emit(Opcode.WithEnd);
		bytecode.PatchShort(exitLoc, bytecode.OpIndex);
	}

	private void EmitSwitch(SwitchStmt statement)
	{
		bytecode.Emit(Opcode.SetIndex);
		var       caseTestLoc  = bytecode.EmitNumberOperandPlaceholder();
		List<int> caseStarts   = [];
		List<int> breakPatches = [];
		_breakPatches.Push(breakPatches);
		foreach (var switchCase in statement.Cases)
		{
			var start = bytecode.OpIndex;
			foreach (var _ in switchCase.Labels) caseStarts.Add(start);
			List<int> continuePatches = [];
			if (grammar == ScriptGrammar.GS1) _continuePatches.Push(continuePatches);
			EmitStatements(switchCase.Body);
			if (grammar == ScriptGrammar.GS1) _continuePatches.Pop();
			PatchAll(continuePatches, start);
		}

		_breakPatches.Pop();
		if (grammar == ScriptGrammar.GS2)
		{
			bytecode.Emit(Opcode.SetIndex);
			breakPatches.Add(bytecode.EmitNumberOperandPlaceholder());
		}

		bytecode.PatchShort(caseTestLoc, bytecode.OpIndex);
		Emit(statement.Expression);
		var caseIndex = 0;
		foreach (var switchCase in statement.Cases)
		foreach (var label in switchCase.Labels)
		{
			if (label != null)
			{
				bytecode.Emit(Opcode.CopyLastOp);
				Emit(label);
				bytecode.Emit(Opcode.Eq);
				bytecode.Emit(Opcode.SetIndexTrue);
			}
			else bytecode.Emit(Opcode.SetIndex);

			bytecode.EmitDynamicNumber(caseStarts[caseIndex++]);
		}

		PatchAll(breakPatches, bytecode.OpIndex);
		bytecode.Emit(Opcode.IndexDec);
	}

	private void EmitGoto(GotoStmt statement)
	{
		bytecode.Emit(Opcode.SetIndex);
		if (_labelAddresses.Peek().TryGetValue(statement.Label, out var address))
		{
			bytecode.EmitDynamicNumber(address);
			return;
		}

		var patches                                                                          = _pendingGotoPatches.Peek();
		if (!patches.TryGetValue(statement.Label, out var pending)) patches[statement.Label] = pending = [];
		pending.Add(bytecode.EmitNumberOperandPlaceholder());
	}

	private void EmitLabel(LabelStmt statement)
	{
		_labelAddresses.Peek()[statement.Label] = bytecode.OpIndex;
		var patches = _pendingGotoPatches.Peek();
		if (!patches.Remove(statement.Label, out var pending)) return;
		PatchAll(pending, bytecode.OpIndex);
	}

	private void EmitNewStatement(NewStmt statement)
	{
		if (grammar == ScriptGrammar.GS2 && _cachedVariables.TryPop(out var cache))
		{
			try
			{
				EmitNewStatement(statement);
			}
			finally
			{
				_cachedVariables.Push(cache);
			}

			return;
		}

		foreach (var arg in statement.Args) Emit(arg);
		if (grammar == ScriptGrammar.GS2 && statement.Args.Count == 0)
		{
			bytecode.Emit(Opcode.TypeVar);
			bytecode.EmitDynamicStringIndex(bytecode.GetString("unknown_object"));
		}
		else bytecode.Emit(Opcode.InlineNew);

		bytecode.Emit(Opcode.CopyLastOp);
		bytecode.Emit(Opcode.CopyLastOp);
		bytecode.Emit(Opcode.CopyLastOp);
		bytecode.Emit(Opcode.TypeString);
		bytecode.EmitDynamicStringIndex(bytecode.GetString(statement.TypeName));
		bytecode.Emit(Opcode.ConvToString);
		bytecode.Emit(Opcode.NewObject);
		bytecode.Emit(Opcode.Assign);
		bytecode.Emit(Opcode.ConvToObject);
		bytecode.Emit(Opcode.With);
		var withLoc       = bytecode.EmitNumberOperandPlaceholder();
		var previousCount = _newObjectCount++;
		EmitStatements(statement.Body);
		bytecode.Emit(Opcode.WithEnd);
		bytecode.PatchShort(withLoc, bytecode.OpIndex);
		for (var i = 0; i < _newObjectCount - previousCount; ++i)
		{
			bytecode.Emit(Opcode.TypeArray);
			bytecode.Emit(Opcode.SwapLastOps);
			bytecode.Emit(Opcode.TypeVar);
			bytecode.EmitDynamicStringIndex(bytecode.GetString("addcontrol"));
			bytecode.Emit(Opcode.Call);
			bytecode.Emit(Opcode.IndexDec);
		}

		_newObjectCount--;
	}
}