using System.Collections.Generic;
using System.Globalization;
using Preagonal.Scripting.GS2Compiler.ByteCode;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.ExpressionAnalysis;
using static Preagonal.Scripting.GS2Compiler.Emission.OperatorOpcodes;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal sealed partial class Emitter
{
	private void EmitBinary(BinaryExpr binary, EmitOptions options)
	{
		switch (binary)
		{
			case { Op: "=" }:
				EmitAssignment(binary, options.CopyAssignmentTarget);
				break;
			case { Op: var op } when IsCompoundAssign(op):
				EmitCompoundAssignment(binary, options.PreservePostfixValue);
				break;
			case { Op: "&&" or "||" }:
				if (!options.ControlLogical && !options.LeftNegatedControlAnd && HasNestedLogical(binary, binary.Op)) EmitLogicalChain(binary, options.LogicalInline, options.SuppressedLogicalPatchOffset);
				else EmitLogical(binary, options);
				break;
			case { Op: "@" } when _dynamicMethodName:
				EmitDynamicNameConcat(binary);
				break;
			case { Op: " " or "\n" or "\t" }:
				EmitSpacedConcat(binary);
				break;
			case { Op: "==" or "!=", Left: StringCastExpr { Expression: MemberExpr left }, Right: StringCastExpr { Expression: MemberExpr right } } when grammar == ScriptGrammar.GS1:
				Emit(left);
				Emit(right);
				bytecode.Emit(Opcode.ConvToString);
				bytecode.Emit(BinaryOpcode(binary.Op));
				bytecode.Emit(Opcode.ConvToString);
				break;
			case { Op: "==" or "!=", Left: StringCastExpr { Expression: MemberExpr or ArrayLiteralExpr } left, Right: StringCastExpr { Expression: ArrayLiteralExpr right } } when grammar == ScriptGrammar.GS1:
				Emit(left.Expression);
				Emit(new StringCastExpr(right));
				bytecode.Emit(BinaryOpcode(binary.Op));
				bytecode.Emit(Opcode.ConvToString);
				break;
			default:
				EmitLeftOperand(binary);
				EmitRightOperand(binary);
				bytecode.Emit(BinaryOpcode(binary.Op));
				break;
		}
	}

	private void EmitAssignment(BinaryExpr assignment, bool copyTarget)
	{
		switch (assignment.Left)
		{
			case MultiArrayIndexExpr left:
				EmitMultiArrayIndex(left, true);
				if (copyTarget) bytecode.Emit(Opcode.CopyLastOp);
				EmitAssignedValue(assignment.Right);
				bytecode.Emit(Opcode.ArrayMultiDimAssign);
				break;
			case ArrayIndexExpr left:
				EmitArrayIndex(left, true);
				if (copyTarget && grammar != ScriptGrammar.GS1) bytecode.Emit(Opcode.CopyLastOp);
				EmitAssignedValue(assignment.Right);
				bytecode.Emit(Opcode.ArrayAssign);
				if (copyTarget && grammar == ScriptGrammar.GS1) EmitArrayIndex(left, false);
				break;
			default:
				Emit(assignment.Left);
				if (copyTarget) bytecode.Emit(Opcode.CopyLastOp);
				EmitAssignedValue(assignment.Right);
				bytecode.Emit(Opcode.Assign);
				break;
		}
	}

	private void EmitAssignedValue(Expr value) => Emit(value, EmitOptions.Value with { CopyAssignmentTarget = IsAssignment(value) });

	private void EmitCompoundAssignment(BinaryExpr assignment, bool preserveValue)
	{
		var keepValue = grammar == ScriptGrammar.GS2 && preserveValue;
		switch (assignment.Left)
		{
			case MultiArrayIndexExpr left:
				EmitMultiArrayIndex(left, true);
				EmitMultiArrayIndex(left, false);
				EmitCompoundOperation(assignment);
				bytecode.Emit(Opcode.ArrayMultiDimAssign);
				if (keepValue) EmitMultiArrayIndex(left, false);
				break;
			case ArrayIndexExpr left:
				EmitArrayIndex(left, true);
				EmitArrayIndex(left, false);
				EmitCompoundOperation(assignment);
				bytecode.Emit(Opcode.ArrayAssign);
				if (keepValue) EmitArrayIndex(left, false);
				break;
			default:
				Emit(assignment.Left);
				if (keepValue) bytecode.Emit(Opcode.CopyLastOp);
				bytecode.Emit(Opcode.CopyLastOp);
				EmitCompoundOperation(assignment);
				bytecode.Emit(Opcode.Assign);
				break;
		}
	}

	private void EmitCompoundOperation(BinaryExpr assignment)
	{
		if (assignment.Op == "@=")
		{
			bytecode.Emit(Opcode.ConvToString);
			EmitText(assignment.Right);
		}
		else
		{
			bytecode.Emit(Opcode.ConvToFloat);
			EmitNumeric(assignment.Right);
		}

		bytecode.Emit(CompoundOpcode(assignment.Op));
	}

	private void EmitLogical(BinaryExpr logical, EmitOptions options)
	{
		var        isAnd               = logical.Op == "&&";
		var        controlLogical      = options.ControlLogical;
		List<int>? localSuccessPatches = null;
		List<int>? localFailPatches    = null;
		var        localSuccessStart   = 0;
		var        localFailStart      = 0;
		if (isAnd && controlLogical && _conditionSuccessPatches.TryPeek(out localSuccessPatches)) localSuccessStart = localSuccessPatches.Count;
		if (!isAnd && controlLogical && _conditionFailPatches.TryPeek(out localFailPatches)) localFailStart         = localFailPatches.Count;

		EmitLogicalLeft(logical, options);
		if (localSuccessPatches != null) ResolveLocalPatches(localSuccessPatches, localSuccessStart, bytecode.OpIndex);
		if (localFailPatches != null) ResolveLocalPatches(localFailPatches, localFailStart, bytecode.OpIndex + 1);

		bytecode.Emit(isAnd ? controlLogical ? Opcode.If : Opcode.And : Opcode.Or);
		var loc = bytecode.EmitNumberOperandPlaceholder();
		EmitLogicalOperand(logical.Right, EmitOptions.Operand with { ControlLogical = controlLogical, NegatedLogical = options.NegatedLogical });
		if (options.LogicalInline) bytecode.Emit(Opcode.InlineConditional);
		if (isAnd && controlLogical && _conditionFailPatches.TryPeek(out var failPatches)) failPatches.Add(loc);
		else if (!isAnd && controlLogical && _conditionSuccessPatches.TryPeek(out var successPatches)) successPatches.Add(loc);
		else bytecode.PatchShort(loc, LogicalEnd(options.LogicalInline, options.SuppressedLogicalPatchOffset));
	}

	private void EmitLogicalLeft(BinaryExpr logical, EmitOptions options)
	{
		var valueOnLeft = logical.Op == "||" && (logical.Left is BinaryExpr { Op: "&&" } || grammar == ScriptGrammar.GS1 && logical.Left is BinaryExpr { Op: "||" });
		EmitLogicalOperand(
			logical.Left,
			EmitOptions.Operand with
			{
				SuppressedLogicalPatchOffset = valueOnLeft ? 0 : LeftPatchOffset(logical, options),
				ControlLogical = options.ControlLogical && !valueOnLeft,
				NegatedLogical = options.NegatedLogical,
				LeftNegatedControlAnd = grammar != ScriptGrammar.GS1 && options.ControlLogical && logical.Left is UnaryExpr { Op: "!", Expression: BinaryExpr { Op: "&&" } },
			}
		);
	}

	private int LeftPatchOffset(BinaryExpr logical, EmitOptions options)
	{
		if (logical.Left is not BinaryExpr { Op: "&&" or "||" } left) return 0;
		if (options.ControlLogical && logical.Op == "||") return 6;
		return logical.Op == "&&" && left.Op == "||" || options.NegatedLogical || grammar == ScriptGrammar.GS2 ? 0 : 1;
	}

	private void EmitLogicalOperand(Expr operand, EmitOptions options)
	{
		var assignment = grammar == ScriptGrammar.GS1 && IsAssignment(operand);
		Emit(operand, options with { CopyAssignmentTarget = assignment });
		if (assignment || !IsBooleanExpr(operand) && NeedsNumericConversion(operand)) bytecode.Emit(Opcode.ConvToFloat);
	}

	private void ResolveLocalPatches(List<int> patches, int start, int target)
	{
		for (var i = start; i < patches.Count; ++i) bytecode.PatchShort(patches[i], target);
		patches.RemoveRange(start, patches.Count - start);
	}

	private int LogicalEnd(bool logicalInline, int suppressedPatchOffset) => bytecode.OpIndex + (logicalInline ? -1 : suppressedPatchOffset);

	private void EmitLogicalChain(BinaryExpr logical, bool logicalInline, int suppressedLogicalPatchOffset)
	{
		List<Expr> terms = [];
		FlattenLogical(logical, logical.Op, terms);
		List<int> patches = [];
		for (var i = 0; i < terms.Count - 1; ++i)
		{
			EmitLogicalTerm(terms[i]);
			bytecode.Emit(logical.Op == "&&" ? Opcode.And : Opcode.Or);
			patches.Add(bytecode.EmitNumberOperandPlaceholder());
		}

		EmitLogicalTerm(terms[^1]);
		if (logicalInline) bytecode.Emit(Opcode.InlineConditional);
		PatchAll(patches, LogicalEnd(logicalInline, suppressedLogicalPatchOffset));
	}

	private void EmitLogicalTerm(Expr term)
	{
		Emit(term, EmitOptions.Operand with { CopyAssignmentTarget = grammar == ScriptGrammar.GS1 && IsAssignment(term) });
		if (!IsBooleanExpr(term) && (grammar != ScriptGrammar.GS1 || NeedsNumericConversion(term) || IsAssignment(term))) bytecode.Emit(Opcode.ConvToFloat);
	}

	private void EmitDynamicNameConcat(BinaryExpr concat)
	{
		Emit(concat.Left);
		if (grammar == ScriptGrammar.GS1 && concat.Left is StringExpr || NeedsStringConversion(concat.Left)) bytecode.Emit(Opcode.ConvToString);
		Emit(concat.Right);
		if (concat.Right is not StringExpr) bytecode.Emit(Opcode.ConvToString);
		bytecode.Emit(Opcode.Join);
	}

	private void EmitSpacedConcat(BinaryExpr concat)
	{
		if (grammar == ScriptGrammar.GS2 && concat.Left is StringExpr prefix) Emit(new StringExpr(prefix.Value + concat.Op));
		else
		{
			EmitText(concat.Left);
			EmitString(concat.Op);
			bytecode.Emit(Opcode.Join);
		}

		EmitText(concat.Right);
		bytecode.Emit(Opcode.Join);
	}

	private void EmitLeftOperand(BinaryExpr binary)
	{
		Emit(binary.Left);
		if (binary.Op == "@" && NeedsStringConversion(binary.Left)) bytecode.Emit(Opcode.ConvToString);
		if ((IsNumericOp(binary.Op) || IsComparisonOp(binary.Op)) && NeedsNumericConversion(binary.Left)) bytecode.Emit(Opcode.ConvToFloat);
		if (IsComparisonOp(binary.Op) && binary.Left is UnaryExpr { Op: "++" or "--", Postfix: true }) bytecode.Emit(Opcode.ConvToFloat);
		if (binary.Op == "%" && binary.Left is BinaryExpr { Op: "+=" or "-=" or "*=" or "/=" or "%=" }) bytecode.Emit(Opcode.ConvToFloat);
		if ((grammar == ScriptGrammar.GS2 ? binary.Op is "&" or "|" or "xor" or "<<" or ">>" : binary.Op == "&") && NeedsNumericConversion(binary.Left)) bytecode.Emit(Opcode.ConvToFloat);
		if (grammar == ScriptGrammar.GS1 && binary.Op == "@" && binary.Left is StringCastExpr && binary.Right is TernaryExpr) bytecode.Emit(Opcode.ConvToString);
		if (grammar == ScriptGrammar.GS1 && IsNumericOp(binary.Op) && UsesPreviewSpriteTernary(binary.Left)) bytecode.Emit(Opcode.ConvToFloat);
	}

	private void EmitRightOperand(BinaryExpr binary)
	{
		Emit(binary.Right, EmitOptions.Value with { CopyAssignmentTarget = IsAssignment(binary.Right) });
		if ((IsNumericOp(binary.Op) || IsComparisonOp(binary.Op)) && NeedsNumericConversion(binary.Right)) bytecode.Emit(Opcode.ConvToFloat);
		if (grammar == ScriptGrammar.GS2 && binary.Op is "&" or "|" or "xor" or "<<" or ">>" && NeedsNumericConversion(binary.Right)) bytecode.Emit(Opcode.ConvToFloat);
		if (grammar == ScriptGrammar.GS1 && IsNumericOp(binary.Op) && UsesSignTernary(binary.Right)) bytecode.Emit(Opcode.ConvToFloat);
		if (binary.Op == "@" && (_dynamicMethodName || NeedsStringConversion(binary.Right))) bytecode.Emit(Opcode.ConvToString);
	}

	private void EmitUnary(UnaryExpr unary, EmitOptions options)
	{
		switch (unary)
		{
			case { Op: "-", Expression: NumberExpr number }:
				EmitNativeNumber(-double.Parse(number.Text, CultureInfo.InvariantCulture));
				break;
			case { Op: "-", Expression: var value }:
				Emit(value);
				if (NeedsNumericConversion(value) || grammar == ScriptGrammar.GS1 && value is CastExpr or TernaryExpr) bytecode.Emit(Opcode.ConvToFloat);
				bytecode.Emit(Opcode.UnarySub);
				break;
			case { Op: "!", Expression: var value }:
				Emit(value, EmitOptions.Operand with { CopyAssignmentTarget = grammar == ScriptGrammar.GS1 && IsAssignment(value), ControlLogical = options.LeftNegatedControlAnd, NegatedLogical = true });
				if (!IsBooleanExpr(value)) bytecode.Emit(Opcode.ConvToFloat);
				bytecode.Emit(Opcode.Not);
				break;
			case { Op: "~" }:
				EmitNumeric(unary.Expression);
				bytecode.Emit(Opcode.BitInvert);
				break;
			case { Op: "++" }:
				EmitStep(unary, Opcode.Inc, options.PreservePostfixValue);
				break;
			case { Op: "--" }:
				EmitStep(unary, Opcode.Dec, options.PreservePostfixValue);
				break;
		}
	}

	private void EmitStep(UnaryExpr unary, Opcode step, bool preserveValue)
	{
		Emit(unary.Expression);
		if (unary.Postfix && preserveValue)
		{
			bytecode.Emit(Opcode.CopyLastOp);
			bytecode.Emit(Opcode.ConvToFloat);
			bytecode.Emit(Opcode.SwapLastOps);
		}

		bytecode.Emit(step);
		if (unary.Postfix || !preserveValue) bytecode.Emit(Opcode.IndexDec);
	}

	private void EmitTernary(TernaryExpr ternary, int? chainedSuccessLoc = null)
	{
		Emit(ternary.Condition, EmitOptions.Operand with { CopyAssignmentTarget = grammar == ScriptGrammar.GS1 && IsAssignment(ternary.Condition) });
		if (!IsBooleanExpr(ternary.Condition)) bytecode.Emit(Opcode.ConvToFloat);
		if (chainedSuccessLoc.HasValue) bytecode.PatchShort(chainedSuccessLoc.Value, bytecode.OpIndex);
		bytecode.Emit(Opcode.If);
		var failLoc = bytecode.EmitNumberOperandPlaceholder();
		EmitTernaryBranch(ternary.WhenTrue);
		bytecode.PatchShort(failLoc, bytecode.OpIndex + 1);
		bytecode.Emit(Opcode.SetIndex);
		var successLoc = bytecode.EmitNumberOperandPlaceholder();
		if (grammar == ScriptGrammar.GS1 && ternary.WhenFalse is TernaryExpr nested) EmitTernary(nested, successLoc);
		else
		{
			EmitTernaryBranch(ternary.WhenFalse);
			bytecode.PatchShort(successLoc, bytecode.OpIndex);
		}
	}

	private void EmitTernaryBranch(Expr branch) => Emit(branch, EmitOptions.Value with { CopyAssignmentTarget = grammar == ScriptGrammar.GS2 && IsAssignment(branch) });

	private void EmitIn(InExpr inExpr)
	{
		Emit(inExpr.Expression);
		if (inExpr.Upper == null)
		{
			Emit(inExpr.Lower);
			bytecode.Emit(Opcode.ConvToObject);
			bytecode.Emit(Opcode.InObj);
			return;
		}

		EmitNumeric(inExpr.Lower);
		EmitNumeric(inExpr.Upper);
		bytecode.Emit(Opcode.InRange);
		bytecode.EmitNumberOperand((inExpr.LowerExclusive ? 2 : 0) | (inExpr.UpperExclusive ? 1 : 0));
	}
}