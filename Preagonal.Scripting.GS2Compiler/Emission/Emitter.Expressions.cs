using System.Collections.Generic;
using System.Globalization;
using Preagonal.Scripting.GS2Compiler.ByteCode;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.ExpressionAnalysis;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal sealed partial class Emitter
{
	private void Emit(Expr expr) => Emit(expr, EmitOptions.Value);

	private void Emit(Expr expr, EmitOptions options)
	{
		// Native inline expressions are compiled outside the function variable cache.
		if (_cachedVariables.Count > 0 && (grammar == ScriptGrammar.GS1 ? IsGs1EmbeddedExpression(expr) : IsGs2InlineExpression(expr)))
		{
			var cache = _cachedVariables.Pop();
			try
			{
				Emit(expr, options);
			}
			finally
			{
				_cachedVariables.Push(cache);
			}

			return;
		}

		if (TryGetCachedRegister(expr, out var register))
		{
			EmitLoadRegister(register);
			return;
		}

		EmitUncached(expr, options);
	}

	private void EmitUncached(Expr expr, EmitOptions options)
	{
		switch (expr)
		{
			case BinaryExpr binary:
				EmitBinary(binary, options);
				break;
			case UnaryExpr unary:
				EmitUnary(unary, options);
				break;
			case TernaryExpr ternary:
				EmitTernary(ternary);
				break;
			case InExpr inExpr:
				EmitIn(inExpr);
				break;
			case MemberExpr member:
				EmitMember(member);
				break;
			case DynamicMemberExpr member:
				EmitDynamicMember(member);
				break;
			case StringCastExpr cast:
				EmitStringCast(cast);
				break;
			case CastExpr cast:
				EmitCast(cast);
				break;
			case ArrayIndexExpr index:
				EmitArrayIndex(index, false);
				break;
			case MultiArrayIndexExpr index:
				EmitMultiArrayIndex(index, false);
				break;
			case DynamicVarExpr dynamicVar:
				EmitDynamicVariable(dynamicVar);
				break;
			case IdentifierExpr identifier:
				EmitIdentifier(identifier);
				break;
			case CallExpr call:
				EmitCall(call);
				break;
			case ChainedCallExpr call:
				EmitChainedCall(call);
				break;
			case DynamicMethodCallExpr call:
				EmitDynamicMethodCall(call);
				break;
			case MethodCallExpr call:
				EmitMethodCall(call);
				break;
			case NewObjectExpr newObject:
				EmitNewObject(newObject);
				break;
			case NewArrayExpr newArray:
				EmitNewArray(newArray);
				break;
			case LambdaExpr lambda:
				EmitLambda(lambda);
				break;
			default:
				EmitLiteral(expr);
				break;
		}
	}

	private void EmitLiteral(Expr expr)
	{
		switch (expr)
		{
			case EnumExpr enumExpr:
				bytecode.Emit(Op.TypeNumber);
				bytecode.EmitDynamicNumber(enums.TryGetValue(enumExpr.EnumName, out var members) && members.TryGetValue(enumExpr.MemberName, out var value) ? value : 0);
				break;
			case NumberExpr number:
				EmitNativeNumber(double.Parse(number.Text, CultureInfo.InvariantCulture));
				break;
			case StringExpr str:
				EmitString(str.Value);
				break;
			case BoolExpr boolean:
				bytecode.Emit(boolean.Value ? Op.TypeTrue : Op.TypeFalse);
				break;
			case NullExpr:
				bytecode.Emit(Op.TypeNull);
				break;
			case ArrayLiteralExpr array:
				bytecode.Emit(Op.TypeArray);
				EmitReversed(array.Values);
				bytecode.Emit(Op.ArrayEnd);
				break;
		}
	}

	private void EmitIdentifier(IdentifierExpr identifier)
	{
		if (constants.TryGetValue(identifier.Name, out var constant))
		{
			Emit(constant);
			return;
		}

		switch (identifier.Name)
		{
			case "this" when grammar == ScriptGrammar.GS1:
				bytecode.Emit(Op.This);
				break;
			case "temp" when grammar == ScriptGrammar.GS1:
				bytecode.Emit(Op.Temp);
				break;
			case "thiso" when grammar == ScriptGrammar.GS1:
				bytecode.Emit(Op.Thiso);
				break;
			case "player":
				bytecode.Emit(Op.Player);
				break;
			case "playero" when grammar == ScriptGrammar.GS1:
				bytecode.Emit(Op.Playero);
				break;
			case "level":
				bytecode.Emit(Op.Level);
				break;
			case "pi":
				bytecode.Emit(Op.Pi);
				break;
			case "params":
				bytecode.Emit(Op.Params);
				break;
			default:
				EmitVariable(identifier.Name);
				break;
		}
	}

	private void EmitMember(MemberExpr member)
	{
		EmitMemberOwner(member.Object);
		if (NeedsObjectConversion(member.Object) || member.Object is not IdentifierExpr { Name: "this" } && TryGetCachedRegister(member.Object, out _) || member.Object is ArrayIndexExpr) bytecode.Emit(Op.ConvToObject);
		EmitVariable(member.Name);
		bytecode.Emit(Op.MemberAccess);
	}

	private void EmitDynamicMember(DynamicMemberExpr member)
	{
		EmitMemberOwner(member.Object, true);
		if (NeedsObjectConversion(member.Object) || grammar == ScriptGrammar.GS2 && member.Object is ArrayIndexExpr or IdentifierExpr { Name: "this" }) bytecode.Emit(Op.ConvToObject);
		if (!TryEmitGs1NameCast(member.Name))
		{
			EmitDynamicMemberName(member.Name);
			if (grammar == ScriptGrammar.GS1 && NeedsStringConversion(member.Name)) bytecode.Emit(Op.ConvToString);
		}

		bytecode.Emit(Op.MemberAccess);
	}

	private bool TryEmitGs1NameCast(Expr name)
	{
		if (grammar != ScriptGrammar.GS1 || name is not StringCastExpr { Expression: IdentifierExpr or MemberExpr { Object: IdentifierExpr { Name: "temp" } } } cast) return false;
		EmitNumeric(cast.Expression);
		bytecode.Emit(Op.Add);
		return true;
	}

	private void EmitMemberOwner(Expr expr, bool dynamic = false)
	{
		if (expr is IdentifierExpr { Name: "this" } && (!dynamic || grammar == ScriptGrammar.GS1)) bytecode.Emit(Op.This);
		else if (expr is IdentifierExpr { Name: "temp" }) bytecode.Emit(Op.Temp);
		else if (expr is IdentifierExpr { Name: "thiso" }) bytecode.Emit(Op.Thiso);
		else if (expr is IdentifierExpr { Name: "playero" }) bytecode.Emit(Op.Playero);
		else Emit(expr);
	}

	private void EmitDynamicMemberName(Expr expr)
	{
		if (grammar == ScriptGrammar.GS2 && expr is StringCastExpr { Expression: StringExpr or BinaryExpr { Op: "@" } } cast) expr = cast.Expression;
		if (grammar != ScriptGrammar.GS2 || !_cachedVariables.TryPop(out var cache))
		{
			Emit(expr);
			return;
		}

		try
		{
			Emit(expr);
		}
		finally
		{
			_cachedVariables.Push(cache);
		}
	}

	private void EmitDynamicVariable(DynamicVarExpr dynamicVar)
	{
		if (grammar == ScriptGrammar.GS1)
		{
			EmitText(dynamicVar.Name);
			bytecode.Emit(Op.ObjFromString);
		}
		else Emit(new CallExpr("makevar", [dynamicVar.Name]));
	}

	private void EmitStringCast(StringCastExpr cast)
	{
		if (grammar == ScriptGrammar.GS1 && cast.Expression is IdentifierExpr id && _tempAliases.TryPeek(out var tempAliases) && tempAliases.Contains(id.Name))
		{
			Emit(new MemberExpr(new IdentifierExpr("temp"), id.Name));
			bytecode.Emit(Op.ConvToString);
			return;
		}

		Emit(cast.Expression);
		if (grammar == ScriptGrammar.GS1 || NeedsStringConversion(cast.Expression)) bytecode.Emit(Op.ConvToString);
		if (grammar == ScriptGrammar.GS1 && ExpressionTypeOf(cast.Expression) == ExprType.Array) bytecode.Emit(Op.MemberAccess);
	}

	private void EmitCast(CastExpr cast)
	{
		switch (cast.Type)
		{
			case "int":
				EmitNumeric(cast.Expression);
				bytecode.Emit(Op.Int);
				break;
			case "float":
				EmitNumeric(cast.Expression);
				break;
			case "_":
				Emit(cast.Expression);
				if (cast.Expression is not StringExpr) bytecode.Emit(Op.ConvToString);
				bytecode.Emit(Op.Translate);
				break;
		}
	}

	private void EmitArrayIndex(ArrayIndexExpr expr, bool assignmentTarget)
	{
		Emit(expr.Target);
		if (grammar == ScriptGrammar.GS2 || expr.Target is not ArrayIndexExpr) bytecode.Emit(Op.ConvToObject);
		EmitNumeric(expr.Index);
		if (!assignmentTarget) bytecode.Emit(Op.Array);
	}

	private void EmitMultiArrayIndex(MultiArrayIndexExpr expr, bool assignmentTarget)
	{
		Emit(expr.Target);
		bytecode.Emit(Op.ConvToObject);
		foreach (var index in expr.Indices) EmitNumeric(index);
		if (!assignmentTarget) bytecode.Emit(Op.ArrayMultiDim);
	}

	private void EmitNewObject(NewObjectExpr newObject)
	{
		if (grammar == ScriptGrammar.GS1) bytecode.GetString(newObject.TypeName);
		if (newObject.Args.Count == 1)
		{
			Emit(newObject.Args[0]);
			bytecode.Emit(Op.InlineNew);
		}
		else EmitVariable("unknown_object");

		EmitString(newObject.TypeName);
		bytecode.Emit(Op.NewObject);
	}

	private void EmitNewArray(NewArrayExpr newArray)
	{
		for (var i = 0; i < newArray.Dimensions.Count; ++i)
		{
			Emit(newArray.Dimensions[i]);
			bytecode.Emit(i == 0 ? Op.ArrayNew : Op.ArrayNewMultiDim);
		}
	}

	private void EmitLambda(LambdaExpr lambda)
	{
		EmitFunction(new(lambda.Name, null, true, lambda.Args, lambda.Body), true);
		bytecode.Emit(Op.This);
		EmitVariable(lambda.Name);
		bytecode.Emit(Op.MemberAccess);
		bytecode.Emit(Op.ConvToObject);
	}

	private void EmitLoadRegister(int register)
	{
		bytecode.Emit(Op.LoadRegister);
		bytecode.EmitNumberOperand(register);
	}

	private void EmitAll(List<Expr> expressions)
	{
		foreach (var expression in expressions) Emit(expression);
	}

	private void EmitReversed(List<Expr> expressions)
	{
		for (var i = expressions.Count - 1; i >= 0; --i) Emit(expressions[i]);
	}

	private void EmitNumeric(Expr expr)
	{
		Emit(expr);
		if (NeedsNumericConversion(expr)) bytecode.Emit(Op.ConvToFloat);
	}

	private void EmitText(Expr expr)
	{
		Emit(expr);
		if (NeedsStringConversion(expr)) bytecode.Emit(Op.ConvToString);
	}

	private void EmitObject(Expr expr)
	{
		Emit(expr);
		if (NeedsObjectConversion(expr)) bytecode.Emit(Op.ConvToObject);
	}

	private void EmitObjectOrElement(Expr expr)
	{
		Emit(expr);
		if (NeedsObjectConversion(expr) || expr is ArrayIndexExpr) bytecode.Emit(Op.ConvToObject);
	}

	private bool NeedsNumericConversion(Expr expr) =>
		grammar == ScriptGrammar.GS2 && expr is IdentifierExpr { Name: "pi" } ? false : grammar == ScriptGrammar.GS2 && expr is CastExpr { Type: "int" or "float" } or TernaryExpr || ExpressionTypeOf(expr) != ExprType.Number;

	private bool NeedsStringConversion(Expr expr) => grammar == ScriptGrammar.GS2 && expr is TernaryExpr or CastExpr { Type: "_" } || ExpressionTypeOf(expr) != ExprType.String;
}