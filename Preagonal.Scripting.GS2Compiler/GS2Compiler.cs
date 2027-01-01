using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Preagonal.Scripting.GS2Compiler.ByteCode;
using Preagonal.Scripting.GS2Compiler.Parsing;
using Preagonal.Scripting.GSAst;

namespace Preagonal.Scripting.GS2Compiler;

internal static class GS2Compiler
{
	public static CompilerResponse Compile(string code, string type, string name, bool withHeader, ScriptGrammar grammar)
	{
		var parseResult = grammar switch
		{
			ScriptGrammar.GS2 => AntlrGs2Parser.Parse(code),
			ScriptGrammar.GS1 => AntlrGs1Parser.Parse(code),
			_                 => AntlrGs2Parser.Parse(code),
		};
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

	private sealed class Emitter(BytecodeWriter bytecode, Dictionary<string, Expr> constants, Dictionary<string, Dictionary<string, int>> enums, ScriptGrammar grammar)
	{
		public SortedSet<string> JoinedClasses { get; } = new(StringComparer.Ordinal);

		private readonly Stack<List<int>>                                                 _breakPatches            = new();
		private readonly Stack<List<int>>                                                 _continuePatches         = new();
		private readonly Stack<Dictionary<string, (List<int> Break, List<int> Continue)>> _labeledLoops            = new([new(StringComparer.Ordinal)]);
		private readonly Stack<List<int>>                                                 _conditionFailPatches    = new();
		private readonly Stack<List<int>>                                                 _conditionSuccessPatches = new();
		private readonly Stack<HashSet<string>>                                           _tempAliases             = new();

		private readonly Stack<Dictionary<Expr, int>> _cachedVariables = new();

		// Labels aren't lexically nested within a function the way loops are, so each function
		// just gets one flat dictionary - but a lambda expression triggers a nested EmitFunction
		// call while the enclosing function's emission is still in progress (see the LambdaExpr
		// case in Emit), so these are stacked per function-emission, not per-loop.
		// Seeded with one base scope so a goto/label statement written at top level (outside any
		// function) also resolves, without EmitFunction needing to special-case "am I nested".
		private readonly Stack<Dictionary<string, int>>       _labelAddresses     = new([new(StringComparer.Ordinal)]);
		private readonly Stack<Dictionary<string, List<int>>> _pendingGotoPatches = new([new(StringComparer.Ordinal)]);
		private          int                                  _newObjectCount;
		private          bool                                 _dynamicMethodName;

		public void EmitFunction(FunctionNode node, bool isLambda = false)
		{
			bytecode.Emit(Op.SetIndex);
			var jmpLoc                                               = bytecode.EmitNumberOperandPlaceholder();
			var functionName                                         = node.Public && (grammar == ScriptGrammar.GS1 || node.ObjectName != "universe") ? "public." : "";
			if (!string.IsNullOrEmpty(node.ObjectName)) functionName += node.ObjectName + ".";
			functionName += node.Name;
			if (grammar == ScriptGrammar.GS1 && node.ObjectName == "universe") functionName = (node.Public ? "public." : "") + node.Name + "," + functionName;
			var addedFunction                                                               = bytecode.AddFunction(functionName, node.Name, node.ObjectName != null, bytecode.OpIndex, 0);
			if (grammar == ScriptGrammar.GS2 && addedFunction && node.ObjectName == null && node.Name == "onServerListerConnect")
				bytecode.AddFunction("universe." + node.Name, node.Name, true, bytecode.OpIndex, 0);
			_tempAliases.Push(CollectTempAliases(node));
			_labelAddresses.Push(new(StringComparer.Ordinal));
			_pendingGotoPatches.Push(new(StringComparer.Ordinal));
			_labeledLoops.Push(new(StringComparer.Ordinal));
			bytecode.Emit(Op.TypeArray);
			for (var i = node.Args.Count - 1; i >= 0; --i) Emit(node.Args[i]);
			bytecode.Emit(Op.FuncParamsEnd);
			bytecode.Emit(Op.Jmp);
			if (node.Body.Exists(ContainsCall)) bytecode.Emit(Op.CmdCall);
			Dictionary<string, Expr>             cacheBindings        = new(StringComparer.Ordinal);
			Dictionary<string, Expr>             initialCacheBindings = new(StringComparer.Ordinal);
			List<(Expr Expression, bool InLoop)> references           = [];
			foreach (var reference in VariableReferences(new BlockStmt(node.Body)))
			{
				var expression = reference.Expression;
				if (reference.Rebind && expression is MemberExpr rebound)
				{
					cacheBindings[rebound.Name] = rebound;
					continue;
				}

				if (grammar == ScriptGrammar.GS2)
				{
					// Bare cache references reuse the first binding seen for the name.
					if (expression is MemberExpr { Object: IdentifierExpr { Name: "temp" } } tempMember)
					{
						cacheBindings.TryAdd(tempMember.Name, tempMember);
						initialCacheBindings.TryAdd(tempMember.Name, cacheBindings[tempMember.Name]);
					}
					else if (expression is IdentifierExpr identifier)
					{
						cacheBindings.TryAdd(identifier.Name, identifier);
						initialCacheBindings.TryAdd(identifier.Name, cacheBindings[identifier.Name]);
						expression = cacheBindings[identifier.Name];
					}
				}

				references.Add((expression, reference.InLoop));
			}

			var cachedVariables =
				NativeHash.Order(references.GroupBy(reference => reference.Expression), group => group.Key is IdentifierExpr identifier ? identifier.Name : ((IdentifierExpr)((MemberExpr)group.Key).Object).Name + "." + ((MemberExpr)group.Key).Name)
					.Where(group => (!isLambda || grammar == ScriptGrammar.GS1) && (group.Count() >= 5 || group.Any(reference => reference.InLoop)))
					.Select((group, index) => (group.Key, Index: index))
					.ToDictionary(pair => pair.Key, pair => pair.Index);
			foreach (var (reference, index) in cachedVariables)
			{
				if (reference is IdentifierExpr { Name: "params" }) bytecode.Emit(Op.Params);
				else
				{
					if (reference is MemberExpr member) EmitMemberOwner(member.Object);
					bytecode.Emit(Op.TypeVar);
					bytecode.EmitDynamicStringIndex(bytecode.GetString(reference is IdentifierExpr identifier ? identifier.Name : ((MemberExpr)reference).Name));
					if (reference is MemberExpr) bytecode.Emit(Op.MemberAccess);
				}

				bytecode.Emit(Op.ResolveVar);
				bytecode.Emit(Op.StoreRegister);
				bytecode.EmitNumberOperand(index);
				bytecode.Emit(Op.IndexDec);
			}

			foreach (var (name, binding) in initialCacheBindings)
				if (binding is MemberExpr && cachedVariables.TryGetValue(binding, out var register))
					cachedVariables[new IdentifierExpr(name)] = register;
			_cachedVariables.Push(cachedVariables);
			foreach (var statement in node.Body) EmitStatement(statement);
			_cachedVariables.Pop();
			var unresolvedGotoPatches = _pendingGotoPatches.Pop();
			_labeledLoops.Pop();
			_labelAddresses.Pop();
			if (unresolvedGotoPatches.Count > 0) throw new InvalidOperationException($"goto to undefined label(s) in function '{functionName}': {string.Join(", ", unresolvedGotoPatches.Keys)}");
			_tempAliases.Pop();
			var lastStatement = LastMeaningfulStatement(node.Body);
			if (grammar == ScriptGrammar.GS2 ? lastStatement is not ReturnStmt : node.Name != "getPreviewSpriteCount" && (lastStatement == null || !DefinitelyReturns(lastStatement)))
			{
				bytecode.Emit(Op.TypeNumber);
				bytecode.EmitDynamicNumber(0);
				bytecode.Emit(Op.Ret);
			}

			if (!isLambda)
			{
				if (addedFunction) bytecode.AddPrejumpPatch(jmpLoc);
			}
			else bytecode.PatchShort(jmpLoc, bytecode.OpIndex);
		}

		public void EmitTopLevel(List<Stmt> statements)
		{
			foreach (var statement in statements) EmitStatement(statement);
		}

		private IEnumerable<(Expr Expression, bool InLoop, bool Rebind)> VariableReferences(AstNode node, bool inLoop = false)
		{
			if (grammar == ScriptGrammar.GS2 && node is ExprStmt unused && IsUnusedInlineExpression(unused.Expression)) yield break;
			if (grammar == ScriptGrammar.GS2 && node is WithStmt) yield break;
			if (grammar == ScriptGrammar.GS2 && node is StringCastExpr) yield break;
			if (grammar == ScriptGrammar.GS1 && IsGs1EmbeddedExpression(node)) yield break;
			if (grammar == ScriptGrammar.GS2 && IsGs2InlineExpression(node)) yield break;
			if (grammar == ScriptGrammar.GS2 && node is ForEachStmt { Name: MemberExpr { Object: IdentifierExpr { Name: "temp" } } loopName }) yield return (loopName, true, true);
			if (grammar == ScriptGrammar.GS2 && node is MethodCallExpr { Object: IdentifierExpr { Name: "this" or "thiso" } } method) yield return (new MemberExpr(method.Object, method.Name), inLoop, false);
			if (grammar == ScriptGrammar.GS2 && node is DynamicMemberExpr { Object: IdentifierExpr { Name: "this" } } dynamicMember) yield return (dynamicMember.Object, inLoop, false);
			if (grammar == ScriptGrammar.GS2 && node is DynamicMethodCallExpr { Object: IdentifierExpr { Name: "this" } } dynamicMethod) yield return (dynamicMethod.Object, inLoop, false);
			if (node is MemberExpr { Object: IdentifierExpr scope } member && (scope.Name == "this" || grammar == ScriptGrammar.GS2 && scope.Name is "temp" or "thiso"))
			{
				yield return (member, inLoop, false);
				yield break;
			}

			if (node is IdentifierExpr identifier && identifier.Name is not ("this" or "temp" or "thiso" or "playero" or "pi") && (grammar == ScriptGrammar.GS2 || identifier.Name != "params")) yield return (identifier, inLoop, false);
			if (node is CallExpr call &&
			    !BuiltInCalls.ContainsKey(call.Name) &&
			    !NonReversedBuiltInCalls.ContainsKey(call.Name) &&
			    call.Name is not ("arraylen" or "sarraylen" or "waitfor" or "sleep" or "setarray" or "makevar" or "format" or "strtofloat"))
				yield return (new IdentifierExpr(call.Name), inLoop, false);
			if (node is ForStmt { Init: { } init })
				foreach (var reference in VariableReferences(init, true))
					yield return reference;
			IEnumerable<AstNode> children = node switch
			{
				ExprStmt statement          => [statement.Expression],
				ReturnStmt statement        => [statement.Expression],
				InlineStmt statement        => [statement.Statement],
				BlockStmt block             => block.Body,
				IfStmt conditional          => [conditional.Condition, .. conditional.ThenBody, .. conditional.ElseBody],
				ForStmt loop                => [.. new Expr?[] { loop.Condition, loop.Post }.OfType<Expr>(), .. loop.Body],
				WhileStmt loop              => [loop.Condition, .. loop.Body],
				ForEachStmt loop            => [loop.Name, loop.Source, .. loop.Body],
				SwitchStmt statement        => [statement.Expression, .. statement.Cases.SelectMany(item => item.Labels.OfType<Expr>().Cast<AstNode>().Concat(item.Body))],
				WithStmt statement          => [statement.Target, .. statement.Body],
				BinaryExpr binary           => [binary.Left, binary.Right],
				UnaryExpr unary             => [unary.Expression],
				TernaryExpr ternary         => [ternary.Condition, ternary.WhenTrue, ternary.WhenFalse],
				MemberExpr value            => [value.Object],
				DynamicMemberExpr value     => [value.Object, value.Name],
				DynamicVarExpr value        => [value.Name],
				ArrayIndexExpr value        => [value.Target, value.Index],
				MultiArrayIndexExpr value   => [value.Target, .. value.Indices],
				ArrayLiteralExpr value      => value.Values,
				InExpr value                => [.. new Expr?[] { value.Expression, value.Lower, value.Upper }.OfType<Expr>()],
				StringCastExpr value        => [value.Expression],
				CastExpr value              => [value.Expression],
				CallExpr value              => value.Args,
				MethodCallExpr value        => [value.Object, .. value.Args],
				DynamicMethodCallExpr value => [value.Object, .. value.Args],
				_                           => [],
			};
			foreach (var child in children)
			foreach (var reference in VariableReferences(child, inLoop || node is ForStmt or WhileStmt or ForEachStmt))
				yield return reference;
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		private static bool IsGs1EmbeddedExpression(AstNode node) =>
			node is Expr { IsGs1Embedded: true } or DynamicVarExpr or CastExpr { Type: "float" } ||
			node is CallExpr call && (BuiltInCalls.ContainsKey(call.Name) || NonReversedBuiltInCalls.ContainsKey(call.Name) || call.Name is "arraylen" or "sarraylen" or "strtofloat" or "setarray");

		private static bool IsGs2InlineExpression(AstNode node) =>
			node switch
			{
				CastExpr { Type: "int" or "float" } => true,
				CallExpr call => BuiltInCalls.ContainsKey(call.Name) || call.Name != "pow" && NonReversedBuiltInCalls.ContainsKey(call.Name) || call.Name is "arraylen" or "sarraylen" or "waitfor" or "sleep" or "setarray" or "makevar" or "format",
				MethodCallExpr call => call.Name is "size" or "type" or "indices" or "link" or "index" or "length" or "substring" or "pos" or "charat" or "starts" or "ends" or "trim" or "tokenize" or "positions" or "subarray" or "clear" or "add"
					or "delete" or "insert" or "remove" or "replace" or "lower" or "upper",
				_ => false,
			};

		private static bool DefinitelyReturns(Stmt statement) =>
			statement switch
			{
				ReturnStmt                 => true,
				InlineStmt inlineStatement => DefinitelyReturns(inlineStatement.Statement),
				BlockStmt blockStatement   => LastMeaningfulStatement(blockStatement.Body) is { } lastStatement && DefinitelyReturns(lastStatement),
				IfStmt ifStatement         => ifStatement.HasElse && BodyDefinitelyReturns(ifStatement.ThenBody) && BodyDefinitelyReturns(ifStatement.ElseBody),
				_                          => false,
			};

		private static bool BodyDefinitelyReturns(List<Stmt> body) => LastMeaningfulStatement(body) is { } lastStatement && DefinitelyReturns(lastStatement);

		private static Stmt? LastMeaningfulStatement(List<Stmt> body)
		{
			for (var i = body.Count - 1; i >= 0; --i)
				if (body[i] is not BlockStmt { Body.Count: 0 })
					return body[i];
			return null;
		}

		private void Emit(Expr expr) => Emit(expr, false, true, 0);

		private void EmitUnusedExpression(Expr expr)
		{
			Emit(
				expr,
				false,
				true,
				0,
				false,
				false,
				false
			);
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		private static bool IsUnusedInlineExpression(Expr expr) =>
			(IsGs2InlineExpression(expr) || expr is StringCastExpr) &&
			expr switch
			{
				CallExpr call              => call.Name != "waitfor" && !NonReturningBuiltInCalls.Contains(call.Name),
				MethodCallExpr call        => !NonReturningMethodCalls.Contains(call.Name),
				CastExpr or StringCastExpr => true,
				_                          => false,
			};

		public void EmitStatement(Stmt statement) => EmitStatement(statement, true);

		private void EmitStatement(Stmt statement, bool discardCallReturn)
		{
			if (statement is ExprStmt exprStatement)
			{
				if (grammar == ScriptGrammar.GS2 && IsUnusedInlineExpression(exprStatement.Expression)) return;
				if (!discardCallReturn) Emit(exprStatement.Expression);
				else EmitUnusedExpression(exprStatement.Expression);
				if (!discardCallReturn)
				{
				}
				else if (exprStatement.Expression is CallExpr call && NonReturningBuiltInCalls.Contains(call.Name))
				{
				}
				else if (exprStatement.Expression is MethodCallExpr methodCall && NonReturningMethodCalls.Contains(methodCall.Name))
				{
				}
				else if (exprStatement.Expression is CallExpr or MethodCallExpr or DynamicMethodCallExpr) bytecode.Emit(Op.IndexDec);
			}
			else if (statement is ReturnStmt returnStatement)
			{
				Emit(returnStatement.Expression);
				bytecode.Emit(Op.Ret);
			}
			else if (statement is IfStmt ifStatement) EmitIf(ifStatement);
			else if (statement is ForStmt forStatement) EmitFor(forStatement);
			else if (statement is ForEachStmt forEachStatement) EmitForEach(forEachStatement);
			else if (statement is WhileStmt whileStatement) EmitWhile(whileStatement);
			else if (statement is WithStmt withStatement) EmitWith(withStatement);
			else if (statement is SwitchStmt switchStatement) EmitSwitch(switchStatement);
			else if (statement is BreakStmt breakStatement) EmitBreak(breakStatement.Label);
			else if (statement is ContinueStmt continueStatement) EmitContinue(continueStatement.Label);
			else if (statement is GotoStmt gotoStatement) EmitGoto(gotoStatement);
			else if (statement is LabelStmt labelStatement) EmitLabel(labelStatement);
			else if (statement is InlineStmt inlineStatement) EmitStatement(inlineStatement.Statement);
			else if (statement is BlockStmt blockStatement)
				foreach (var stmt in blockStatement.Body)
					EmitStatement(stmt);
			else if (statement is NewStmt newStatement) EmitNewStatement(newStatement);
		}

		private void EmitIf(IfStmt statement)
		{
			if (grammar == ScriptGrammar.GS2 && statement.Condition is BoolExpr && statement.ThenBody.Count == 0 && statement.ElseBody.Count == 0) return;
			if (statement.ThenBody.Count == 0 && statement.ElseBody.Count == 0)
			{
				Emit(statement.Condition, false, false, 0);
				bytecode.Emit(Op.IndexDec);
				return;
			}

			List<int> conditionFailPatches    = [];
			List<int> conditionSuccessPatches = [];
			_conditionFailPatches.Push(conditionFailPatches);
			_conditionSuccessPatches.Push(conditionSuccessPatches);
			if (UsesInlineForCondition(statement.Condition)) Emit(statement.Condition);
			else Emit(statement.Condition, false, false, 0, true);
			_conditionSuccessPatches.Pop();
			_conditionFailPatches.Pop();
			if (!IsBooleanExpr(statement.Condition) && (NeedsNumericConversion(statement.Condition) || grammar == ScriptGrammar.GS1 && statement.Condition is TernaryExpr)) bytecode.Emit(Op.ConvToFloat);
			foreach (var patch in conditionSuccessPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			bytecode.Emit(Op.If);
			var failLoc = bytecode.EmitNumberOperandPlaceholder();
			foreach (var stmt in statement.ThenBody) EmitStatement(stmt);
			var hasElse    = statement.HasElse && (grammar == ScriptGrammar.GS2 || statement.ElseBody.Count > 0);
			var failTarget = bytecode.OpIndex + (hasElse ? 1 : 0);
			bytecode.PatchShort(failLoc, failTarget);
			foreach (var patch in conditionFailPatches) bytecode.PatchShort(patch, failTarget);
			if (hasElse)
			{
				bytecode.Emit(Op.SetIndex);
				var exitLoc = bytecode.EmitNumberOperandPlaceholder();
				foreach (var stmt in statement.ElseBody) EmitStatement(stmt);
				bytecode.PatchShort(exitLoc, bytecode.OpIndex);
			}
		}

		private void EmitFor(ForStmt statement)
		{
			if (statement.Init != null) EmitUnusedExpression(statement.Init);
			var       start                   = bytecode.OpIndex;
			List<int> conditionFailPatches    = [];
			List<int> conditionSuccessPatches = [];
			_conditionFailPatches.Push(conditionFailPatches);
			_conditionSuccessPatches.Push(conditionSuccessPatches);
			if (grammar == ScriptGrammar.GS1) Emit(statement.Condition, statement.Condition is BinaryExpr { Op: "=" }, true, 0);
			else if (UsesInlineForCondition(statement.Condition)) Emit(statement.Condition);
			else Emit(statement.Condition, statement.Condition is BinaryExpr { Op: "=" }, false, 0, true);
			_conditionSuccessPatches.Pop();
			_conditionFailPatches.Pop();
			if (!IsBooleanExpr(statement.Condition) && (NeedsNumericConversion(statement.Condition) || grammar == ScriptGrammar.GS2 && statement.Condition is BinaryExpr { Op: "=" })) bytecode.Emit(Op.ConvToFloat);
			foreach (var patch in conditionSuccessPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			bytecode.Emit(Op.If);
			var       breakLoc     = bytecode.EmitNumberOperandPlaceholder();
			List<int> breakPatches = [];
			_breakPatches.Push(breakPatches);
			List<int> continuePatches = [];
			_continuePatches.Push(continuePatches);
			if (statement.Label != null) _labeledLoops.Peek().Add(statement.Label, (breakPatches, []));
			bytecode.Emit(Op.CmdCall);
			foreach (var stmt in statement.Body) EmitStatement(stmt);
			foreach (var patch in continuePatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			if (statement.Label != null)
				foreach (var patch in _labeledLoops.Peek()[statement.Label].Continue)
					bytecode.PatchShort(patch, statement.Post == null ? start : bytecode.OpIndex);
			if (statement.Post != null) EmitUnusedExpression(statement.Post);
			bytecode.Emit(Op.SetIndex);
			bytecode.EmitDynamicNumber(start);
			_continuePatches.Pop();
			_breakPatches.Pop();
			if (statement.Label != null) _labeledLoops.Peek().Remove(statement.Label);
			bytecode.PatchShort(breakLoc, bytecode.OpIndex);
			foreach (var patch in breakPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			foreach (var patch in conditionFailPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
		}

		private void EmitForEach(ForEachStmt statement)
		{
			Emit(statement.Name);
			if (grammar == ScriptGrammar.GS2 && statement.Name is MemberExpr { Object: IdentifierExpr { Name: "temp" } } loopName && _cachedVariables.TryPeek(out var cache) && cache.TryGetValue(loopName, out var register))
				cache[new IdentifierExpr(loopName.Name)] = register;
			Emit(statement.Source);
			bytecode.Emit(Op.ConvToObject);
			bytecode.Emit(Op.TypeNumber);
			bytecode.EmitDynamicNumber(0);
			var start = bytecode.OpIndex;
			bytecode.Emit(Op.Foreach);
			var       breakLoc     = bytecode.EmitNumberOperandPlaceholder();
			List<int> breakPatches = [];
			_breakPatches.Push(breakPatches);
			List<int> continuePatches = [];
			_continuePatches.Push(continuePatches);
			if (statement.Label != null) _labeledLoops.Peek().Add(statement.Label, (breakPatches, continuePatches));
			bytecode.Emit(Op.CmdCall);
			foreach (var stmt in statement.Body) EmitStatement(stmt);
			foreach (var patch in continuePatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			bytecode.Emit(Op.Inc);
			bytecode.Emit(Op.SetIndex);
			bytecode.EmitDynamicNumber(start);
			_continuePatches.Pop();
			_breakPatches.Pop();
			if (statement.Label != null) _labeledLoops.Peek().Remove(statement.Label);
			bytecode.PatchShort(breakLoc, bytecode.OpIndex);
			foreach (var patch in breakPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			bytecode.Emit(Op.IndexDec);
			if (grammar == ScriptGrammar.GS2)
			{
				bytecode.Emit(Op.IndexDec);
				bytecode.Emit(Op.IndexDec);
			}
		}

		private void EmitWhile(WhileStmt statement)
		{
			var       start                   = bytecode.OpIndex;
			List<int> conditionFailPatches    = [];
			List<int> conditionSuccessPatches = [];
			_conditionFailPatches.Push(conditionFailPatches);
			_conditionSuccessPatches.Push(conditionSuccessPatches);
			Emit(statement.Condition, false, false, 0, true);
			_conditionSuccessPatches.Pop();
			_conditionFailPatches.Pop();
			if (!IsBooleanExpr(statement.Condition) && NeedsNumericConversion(statement.Condition)) bytecode.Emit(Op.ConvToFloat);
			foreach (var patch in conditionSuccessPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			List<int> breakPatches = [];
			_breakPatches.Push(breakPatches);
			List<int> continuePatches = [];
			_continuePatches.Push(continuePatches);
			if (statement.Label != null) _labeledLoops.Peek().Add(statement.Label, (breakPatches, []));
			bytecode.Emit(Op.If);
			var breakLoc = bytecode.EmitNumberOperandPlaceholder();
			breakPatches.Add(breakLoc);
			bytecode.Emit(Op.CmdCall);
			foreach (var stmt in statement.Body) EmitStatement(stmt);
			foreach (var patch in continuePatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			if (statement.Label != null)
				foreach (var patch in _labeledLoops.Peek()[statement.Label].Continue)
					bytecode.PatchShort(patch, start);
			bytecode.Emit(Op.SetIndex);
			bytecode.EmitNumberOperand(start);
			_continuePatches.Pop();
			_breakPatches.Pop();
			if (statement.Label != null) _labeledLoops.Peek().Remove(statement.Label);
			foreach (var patch in breakPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			foreach (var patch in conditionFailPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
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
			bytecode.Emit(Op.ConvToObject);
			bytecode.Emit(Op.With);
			var exitLoc = bytecode.EmitNumberOperandPlaceholder();
			foreach (var stmt in statement.Body) EmitStatement(stmt);
			bytecode.Emit(Op.WithEnd);
			bytecode.PatchShort(exitLoc, bytecode.OpIndex);
		}

		private void EmitSwitch(SwitchStmt statement)
		{
			bytecode.Emit(Op.SetIndex);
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
				foreach (var stmt in switchCase.Body) EmitStatement(stmt);
				if (grammar == ScriptGrammar.GS1) _continuePatches.Pop();
				foreach (var patch in continuePatches) bytecode.PatchShort(patch, start);
			}

			_breakPatches.Pop();
			if (grammar == ScriptGrammar.GS2)
			{
				bytecode.Emit(Op.SetIndex);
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
					bytecode.Emit(Op.CopyLastOp);
					Emit(label);
					bytecode.Emit(Op.Eq);
					bytecode.Emit(Op.SetIndexTrue);
				}
				else bytecode.Emit(Op.SetIndex);

				bytecode.EmitDynamicNumber(caseStarts[caseIndex++]);
			}

			foreach (var patch in breakPatches) bytecode.PatchShort(patch, bytecode.OpIndex);
			bytecode.Emit(Op.IndexDec);
		}

		private void EmitBreak(string? label)
		{
			if (label != null)
			{
				if (!_labeledLoops.Peek().TryGetValue(label, out var loop)) throw new InvalidOperationException($"break to undefined loop label '{label}'");
				bytecode.Emit(Op.SetIndex);
				loop.Break.Add(bytecode.EmitNumberOperandPlaceholder());
				return;
			}

			if (_breakPatches.Count == 0) return;
			bytecode.Emit(Op.SetIndex);
			_breakPatches.Peek().Add(bytecode.EmitNumberOperandPlaceholder());
		}

		private void EmitContinue(string? label)
		{
			if (label != null)
			{
				if (!_labeledLoops.Peek().TryGetValue(label, out var loop)) throw new InvalidOperationException($"continue to undefined loop label '{label}'");
				bytecode.Emit(Op.SetIndex);
				loop.Continue.Add(bytecode.EmitNumberOperandPlaceholder());
				return;
			}

			if (_continuePatches.Count == 0) return;
			bytecode.Emit(Op.SetIndex);
			_continuePatches.Peek().Add(bytecode.EmitNumberOperandPlaceholder());
		}

		private void EmitGoto(GotoStmt statement)
		{
			bytecode.Emit(Op.SetIndex);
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
			foreach (var patch in pending) bytecode.PatchShort(patch, bytecode.OpIndex);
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
				bytecode.Emit(Op.TypeVar);
				bytecode.EmitDynamicStringIndex(bytecode.GetString("unknown_object"));
			}
			else bytecode.Emit(Op.InlineNew);

			bytecode.Emit(Op.CopyLastOp);
			bytecode.Emit(Op.CopyLastOp);
			bytecode.Emit(Op.CopyLastOp);
			bytecode.Emit(Op.TypeString);
			bytecode.EmitDynamicStringIndex(bytecode.GetString(statement.TypeName));
			bytecode.Emit(Op.ConvToString);
			bytecode.Emit(Op.NewObject);
			bytecode.Emit(Op.Assign);
			bytecode.Emit(Op.ConvToObject);
			bytecode.Emit(Op.With);
			var withLoc       = bytecode.EmitNumberOperandPlaceholder();
			var previousCount = _newObjectCount++;
			foreach (var stmt in statement.Body) EmitStatement(stmt);
			bytecode.Emit(Op.WithEnd);
			bytecode.PatchShort(withLoc, bytecode.OpIndex);
			for (var i = 0; i < _newObjectCount - previousCount; ++i)
			{
				bytecode.Emit(Op.TypeArray);
				bytecode.Emit(Op.SwapLastOps);
				bytecode.Emit(Op.TypeVar);
				bytecode.EmitDynamicStringIndex(bytecode.GetString("addcontrol"));
				bytecode.Emit(Op.Call);
				bytecode.Emit(Op.IndexDec);
			}

			_newObjectCount--;
		}

		private void Emit(
			Expr expr,
			bool copyAssignmentTarget,
			bool logicalInline,
			int suppressedLogicalPatchOffset,
			bool controlLogical = false,
			bool negatedLogical = false,
			bool preservePostfixValue = true,
			bool leftNegatedControlAnd = false
		)
		{
			// Native inline expressions are compiled outside the function variable cache.
			if (_cachedVariables.Count > 0 && (grammar == ScriptGrammar.GS1 ? IsGs1EmbeddedExpression(expr) : IsGs2InlineExpression(expr)))
			{
				var cache = _cachedVariables.Pop();
				try
				{
					Emit(
						expr,
						copyAssignmentTarget,
						logicalInline,
						suppressedLogicalPatchOffset,
						controlLogical,
						negatedLogical,
						preservePostfixValue,
						leftNegatedControlAnd
					);
				}
				finally
				{
					_cachedVariables.Push(cache);
				}

				return;
			}

			if (_cachedVariables.TryPeek(out var variables) && variables.TryGetValue(expr, out var cachedRegister))
			{
				bytecode.Emit(Op.LoadRegister);
				bytecode.EmitNumberOperand(cachedRegister);
				return;
			}

			switch (expr)
			{
				case BinaryExpr { Op: "=", Left: MultiArrayIndexExpr left, Right: var right }:
					EmitMultiArrayIndex(left, true);
					if (copyAssignmentTarget) bytecode.Emit(Op.CopyLastOp);
					if (right is BinaryExpr { Op: "=" }) Emit(right, true, true, 0);
					else Emit(right);
					bytecode.Emit(Op.ArrayMultiDimAssign);
					break;
				case BinaryExpr { Op: "=", Left: ArrayIndexExpr left, Right: var right }:
					EmitArrayIndex(left, true);
					if (copyAssignmentTarget && grammar != ScriptGrammar.GS1) bytecode.Emit(Op.CopyLastOp);
					if (right is BinaryExpr { Op: "=" }) Emit(right, true, true, 0);
					else Emit(right);
					bytecode.Emit(Op.ArrayAssign);
					if (copyAssignmentTarget && grammar == ScriptGrammar.GS1) EmitArrayIndex(left, false);
					break;
				case BinaryExpr { Op: "=", Left: var left, Right: var right }:
					Emit(left);
					if (copyAssignmentTarget) bytecode.Emit(Op.CopyLastOp);
					if (right is BinaryExpr { Op: "=" }) Emit(right, true, true, 0);
					else Emit(right);
					bytecode.Emit(Op.Assign);
					break;
				case BinaryExpr { Op: var op, Left: MultiArrayIndexExpr left, Right: var right } when IsCompoundAssign(op):
					EmitMultiArrayIndex(left, true);
					EmitMultiArrayIndex(left, false);
					bytecode.Emit(op == "@=" ? Op.ConvToString : Op.ConvToFloat);
					Emit(right);
					if (op == "@=" && NeedsStringConversion(right)) bytecode.Emit(Op.ConvToString);
					else if (op != "@=" && NeedsNumericConversion(right)) bytecode.Emit(Op.ConvToFloat);
					bytecode.Emit(CompoundOpcode(op));
					bytecode.Emit(Op.ArrayMultiDimAssign);
					if (grammar == ScriptGrammar.GS2 && preservePostfixValue) EmitMultiArrayIndex(left, false);
					break;
				case BinaryExpr { Op: var op, Left: ArrayIndexExpr left, Right: var right } when IsCompoundAssign(op):
					EmitArrayIndex(left, true);
					EmitArrayIndex(left, false);
					bytecode.Emit(op == "@=" ? Op.ConvToString : Op.ConvToFloat);
					Emit(right);
					if (op == "@=" && NeedsStringConversion(right)) bytecode.Emit(Op.ConvToString);
					else if (op != "@=" && NeedsNumericConversion(right)) bytecode.Emit(Op.ConvToFloat);
					bytecode.Emit(CompoundOpcode(op));
					bytecode.Emit(Op.ArrayAssign);
					if (grammar == ScriptGrammar.GS2 && preservePostfixValue) EmitArrayIndex(left, false);
					break;
				case BinaryExpr { Op: var op, Left: var left, Right: var right } when IsCompoundAssign(op):
					Emit(left);
					if (grammar == ScriptGrammar.GS2 && preservePostfixValue) bytecode.Emit(Op.CopyLastOp);
					bytecode.Emit(Op.CopyLastOp);
					bytecode.Emit(op == "@=" ? Op.ConvToString : Op.ConvToFloat);
					Emit(right);
					if (op == "@=" && NeedsStringConversion(right)) bytecode.Emit(Op.ConvToString);
					else if (op != "@=" && NeedsNumericConversion(right)) bytecode.Emit(Op.ConvToFloat);
					bytecode.Emit(CompoundOpcode(op));
					bytecode.Emit(Op.Assign);
					break;
				case BinaryExpr { Op: "&&" or "||" } logical:
					if (!controlLogical && !leftNegatedControlAnd && HasNestedLogical(logical, logical.Op))
					{
						EmitLogicalChain(logical, logicalInline, suppressedLogicalPatchOffset);
						break;
					}

					List<int>? localSuccessPatches = null;
					List<int>? localFailPatches    = null;
					var        localSuccessStart   = 0;
					var        localFailStart      = 0;
					if (logical.Op == "&&" && controlLogical && _conditionSuccessPatches.Count > 0)
					{
						localSuccessPatches = _conditionSuccessPatches.Peek();
						localSuccessStart   = localSuccessPatches.Count;
					}

					if (logical.Op == "||" && controlLogical && _conditionFailPatches.Count > 0)
					{
						localFailPatches = _conditionFailPatches.Peek();
						localFailStart   = localFailPatches.Count;
					}

					var passNegatedControlAnd = grammar != ScriptGrammar.GS1 && controlLogical && logical.Left is UnaryExpr { Op: "!", Expression: BinaryExpr { Op: "&&" } };
					var leftPatchOffset = logical.Left is BinaryExpr { Op: "&&" or "||" }
						? controlLogical && logical.Op == "||" ? 6 : logical.Op == "&&" && logical.Left is BinaryExpr { Op: "||" } || negatedLogical || grammar == ScriptGrammar.GS2 ? 0 : 1
						: 0;
					var valueOnLeft    = logical.Op == "||" && (logical.Left is BinaryExpr { Op: "&&" } || grammar == ScriptGrammar.GS1 && logical.Left is BinaryExpr { Op: "||" });
					var leftAssignment = grammar == ScriptGrammar.GS1 && logical.Left is BinaryExpr { Op: "=" };
					Emit(
						logical.Left,
						leftAssignment,
						false,
						valueOnLeft ? 0 : leftPatchOffset,
						controlLogical && !valueOnLeft,
						negatedLogical,
						true,
						passNegatedControlAnd
					);
					if (leftAssignment || !IsBooleanExpr(logical.Left) && NeedsNumericConversion(logical.Left)) bytecode.Emit(Op.ConvToFloat);
					if (localSuccessPatches != null)
					{
						for (var i = localSuccessStart; i < localSuccessPatches.Count; ++i) bytecode.PatchShort(localSuccessPatches[i], bytecode.OpIndex);
						localSuccessPatches.RemoveRange(localSuccessStart, localSuccessPatches.Count - localSuccessStart);
					}

					if (localFailPatches != null)
					{
						for (var i = localFailStart; i < localFailPatches.Count; ++i) bytecode.PatchShort(localFailPatches[i], bytecode.OpIndex + 1);
						localFailPatches.RemoveRange(localFailStart, localFailPatches.Count - localFailStart);
					}

					bytecode.Emit(logical.Op == "&&" && controlLogical ? Op.If : logical.Op == "&&" ? Op.And : Op.Or);
					var loc             = bytecode.EmitNumberOperandPlaceholder();
					var rightAssignment = grammar == ScriptGrammar.GS1 && logical.Right is BinaryExpr { Op: "=" };
					Emit(
						logical.Right,
						rightAssignment,
						false,
						0,
						controlLogical,
						negatedLogical
					);
					if (rightAssignment || !IsBooleanExpr(logical.Right) && NeedsNumericConversion(logical.Right)) bytecode.Emit(Op.ConvToFloat);
					if (logicalInline) bytecode.Emit(Op.InlineConditional);
					if (logical.Op == "&&" && controlLogical && _conditionFailPatches.Count > 0) _conditionFailPatches.Peek().Add(loc);
					else if (logical.Op == "||" && controlLogical && _conditionSuccessPatches.Count > 0) _conditionSuccessPatches.Peek().Add(loc);
					else bytecode.PatchShort(loc, bytecode.OpIndex - (logicalInline ? 1 : 0) + (!logicalInline ? suppressedLogicalPatchOffset : 0));
					break;
				case TernaryExpr ternary:
					EmitTernary(ternary);
					break;
				case BinaryExpr { Op: "@", Left: var left, Right: var right } when _dynamicMethodName:
					Emit(left);
					if (grammar == ScriptGrammar.GS1 && left is StringExpr || NeedsStringConversion(left)) bytecode.Emit(Op.ConvToString);
					Emit(right);
					if (right is not StringExpr) bytecode.Emit(Op.ConvToString);
					bytecode.Emit(Op.Join);
					break;
				case BinaryExpr { Op: " " or "\n" or "\t", Left: var left, Right: var right } spacedConcat:
					if (grammar == ScriptGrammar.GS2 && left is StringExpr prefix) Emit(new StringExpr(prefix.Value + spacedConcat.Op));
					else
					{
						Emit(left);
						if (NeedsStringConversion(left)) bytecode.Emit(Op.ConvToString);
						bytecode.Emit(Op.TypeString);
						bytecode.EmitDynamicStringIndex(bytecode.GetString(spacedConcat.Op));
						bytecode.Emit(Op.Join);
					}

					Emit(right);
					if (NeedsStringConversion(right)) bytecode.Emit(Op.ConvToString);
					bytecode.Emit(Op.Join);
					break;
				case InExpr inExpr:
					Emit(inExpr.Expression);
					Emit(inExpr.Lower);
					if (inExpr.Upper != null)
					{
						if (!IsNumberExpr(inExpr.Lower)) bytecode.Emit(Op.ConvToFloat);
						Emit(inExpr.Upper);
						if (!IsNumberExpr(inExpr.Upper)) bytecode.Emit(Op.ConvToFloat);
						bytecode.Emit(Op.InRange);
						bytecode.EmitNumberOperand((inExpr.LowerExclusive ? 2 : 0) | (inExpr.UpperExclusive ? 1 : 0));
					}
					else
					{
						bytecode.Emit(Op.ConvToObject);
						bytecode.Emit(Op.InObj);
					}

					break;
				case BinaryExpr { Op: "==" or "!=", Left: StringCastExpr { Expression: MemberExpr left }, Right: StringCastExpr { Expression: MemberExpr right } } castCompare when grammar == ScriptGrammar.GS1:
					Emit(left);
					Emit(right);
					bytecode.Emit(Op.ConvToString);
					bytecode.Emit(BinaryOpcode(castCompare.Op));
					bytecode.Emit(Op.ConvToString);
					break;
				case BinaryExpr { Op: "==" or "!=", Left: StringCastExpr { Expression: MemberExpr left }, Right: StringCastExpr { Expression: ArrayLiteralExpr right } } arrayCastCompare when grammar == ScriptGrammar.GS1:
					Emit(left);
					Emit(new StringCastExpr(right));
					bytecode.Emit(BinaryOpcode(arrayCastCompare.Op));
					bytecode.Emit(Op.ConvToString);
					break;
				case BinaryExpr { Op: "==" or "!=", Left: StringCastExpr { Expression: ArrayLiteralExpr left }, Right: StringCastExpr { Expression: ArrayLiteralExpr right } } arrayPairCastCompare when grammar == ScriptGrammar.GS1:
					Emit(left);
					Emit(new StringCastExpr(right));
					bytecode.Emit(BinaryOpcode(arrayPairCastCompare.Op));
					bytecode.Emit(Op.ConvToString);
					break;
				case BinaryExpr binary:
					Emit(binary.Left);
					if (binary.Op == "@" && NeedsStringConversion(binary.Left)) bytecode.Emit(Op.ConvToString);
					if ((IsNumericOp(binary.Op) || IsComparisonOp(binary.Op)) && NeedsNumericConversion(binary.Left)) bytecode.Emit(Op.ConvToFloat);
					if (IsComparisonOp(binary.Op) && binary.Left is UnaryExpr { Op: "++" or "--", Postfix: true }) bytecode.Emit(Op.ConvToFloat);
					if (binary.Op == "%" && binary.Left is BinaryExpr { Op: "+=" or "-=" or "*=" or "/=" or "%=" }) bytecode.Emit(Op.ConvToFloat);
					if ((grammar == ScriptGrammar.GS2 ? binary.Op is "&" or "|" or "xor" or "<<" or ">>" : binary.Op == "&") && NeedsNumericConversion(binary.Left)) bytecode.Emit(Op.ConvToFloat);
					if (grammar == ScriptGrammar.GS1 && binary.Op == "@" && binary.Left is StringCastExpr && binary.Right is TernaryExpr) bytecode.Emit(Op.ConvToString);
					if (grammar == ScriptGrammar.GS1 && IsNumericOp(binary.Op) && UsesPreviewSpriteTernary(binary.Left)) bytecode.Emit(Op.ConvToFloat);
					Emit(binary.Right, binary.Right is BinaryExpr { Op: "=" }, true, 0);
					if ((IsNumericOp(binary.Op) || IsComparisonOp(binary.Op)) && NeedsNumericConversion(binary.Right)) bytecode.Emit(Op.ConvToFloat);
					if (grammar == ScriptGrammar.GS2 && binary.Op is "&" or "|" or "xor" or "<<" or ">>" && NeedsNumericConversion(binary.Right)) bytecode.Emit(Op.ConvToFloat);
					if (grammar == ScriptGrammar.GS1 && IsNumericOp(binary.Op) && UsesSignTernary(binary.Right)) bytecode.Emit(Op.ConvToFloat);
					if (binary.Op == "@" && (_dynamicMethodName || NeedsStringConversion(binary.Right))) bytecode.Emit(Op.ConvToString);
					bytecode.Emit(BinaryOpcode(binary.Op));
					break;
				case MemberExpr member:
					EmitMemberOwner(member.Object);
					if (NeedsObjectConversion(member.Object) || member.Object is not IdentifierExpr { Name: "this" } && variables?.ContainsKey(member.Object) == true || member.Object is ArrayIndexExpr) bytecode.Emit(Op.ConvToObject);
					bytecode.Emit(Op.TypeVar);
					bytecode.EmitDynamicStringIndex(bytecode.GetString(member.Name));
					bytecode.Emit(Op.MemberAccess);
					break;
				case DynamicMemberExpr member:
					EmitMemberOwner(member.Object, true);
					if (NeedsObjectConversion(member.Object) || grammar == ScriptGrammar.GS2 && member.Object is ArrayIndexExpr or IdentifierExpr { Name: "this" }) bytecode.Emit(Op.ConvToObject);
					if (grammar == ScriptGrammar.GS1 && member.Name is StringCastExpr { Expression: IdentifierExpr or MemberExpr { Object: IdentifierExpr { Name: "temp" } } } nameCast)
					{
						Emit(nameCast.Expression);
						if (NeedsNumericConversion(nameCast.Expression)) bytecode.Emit(Op.ConvToFloat);
						bytecode.Emit(Op.Add);
					}
					else
					{
						EmitDynamicMemberName(member.Name);
						if (grammar == ScriptGrammar.GS1 && NeedsStringConversion(member.Name)) bytecode.Emit(Op.ConvToString);
					}

					bytecode.Emit(Op.MemberAccess);
					break;
				case StringCastExpr { Expression: IdentifierExpr id } when grammar == ScriptGrammar.GS1 && _tempAliases.TryPeek(out var tempAliases) && tempAliases.Contains(id.Name):
					Emit(new MemberExpr(new IdentifierExpr("temp"), id.Name));
					bytecode.Emit(Op.ConvToString);
					break;
				case StringCastExpr cast:
					Emit(cast.Expression);
					if (grammar == ScriptGrammar.GS1 || NeedsStringConversion(cast.Expression)) bytecode.Emit(Op.ConvToString);
					if (grammar == ScriptGrammar.GS1 && ExpressionTypeOf(cast.Expression) == ExprType.Array) bytecode.Emit(Op.MemberAccess);
					break;
				case ArrayIndexExpr index:
					EmitArrayIndex(index, false);
					break;
				case MultiArrayIndexExpr index:
					EmitMultiArrayIndex(index, false);
					break;
				case DynamicVarExpr dynamicVar:
					if (grammar == ScriptGrammar.GS1)
					{
						Emit(dynamicVar.Name);
						if (NeedsStringConversion(dynamicVar.Name)) bytecode.Emit(Op.ConvToString);
						bytecode.Emit(Op.ObjFromString);
					}
					else Emit(new CallExpr("makevar", [dynamicVar.Name]));

					break;
				case IdentifierExpr id when constants.TryGetValue(id.Name, out var constant):
					Emit(constant);
					break;
				case IdentifierExpr { Name: "this" } when grammar == ScriptGrammar.GS1:
					bytecode.Emit(Op.This);
					break;
				case IdentifierExpr { Name: "temp" } when grammar == ScriptGrammar.GS1:
					bytecode.Emit(Op.Temp);
					break;
				case IdentifierExpr { Name: "thiso" } when grammar == ScriptGrammar.GS1:
					bytecode.Emit(Op.Thiso);
					break;
				case IdentifierExpr { Name: "player" }:
					bytecode.Emit(Op.Player);
					break;
				case IdentifierExpr { Name: "playero" } when grammar == ScriptGrammar.GS1:
					bytecode.Emit(Op.Playero);
					break;
				case IdentifierExpr { Name: "level" }:
					bytecode.Emit(Op.Level);
					break;
				case IdentifierExpr { Name: "pi" }:
					bytecode.Emit(Op.Pi);
					break;
				case IdentifierExpr { Name: "params" }:
					bytecode.Emit(Op.Params);
					break;
				case IdentifierExpr id:
					bytecode.Emit(Op.TypeVar);
					bytecode.EmitDynamicStringIndex(bytecode.GetString(id.Name));
					break;
				case EnumExpr enumExpr:
					bytecode.Emit(Op.TypeNumber);
					bytecode.EmitDynamicNumber(enums.TryGetValue(enumExpr.EnumName, out var members) && members.TryGetValue(enumExpr.MemberName, out var value) ? value : 0);
					break;
				case NumberExpr number:
					EmitNativeNumber(double.Parse(number.Text, CultureInfo.InvariantCulture));
					break;
				case StringExpr str:
					bytecode.Emit(Op.TypeString);
					bytecode.EmitDynamicStringIndex(bytecode.GetString(str.Value));
					break;
				case BoolExpr boolean:
					bytecode.Emit(boolean.Value ? Op.TypeTrue : Op.TypeFalse);
					break;
				case NullExpr:
					bytecode.Emit(Op.TypeNull);
					break;
				case UnaryExpr { Op: "-", Expression: NumberExpr number }:
					EmitNativeNumber(-double.Parse(number.Text, CultureInfo.InvariantCulture));
					break;
				case UnaryExpr { Op: "-", Expression: var unaryValue }:
					Emit(unaryValue);
					if (NeedsNumericConversion(unaryValue) || grammar == ScriptGrammar.GS1 && unaryValue is CastExpr or TernaryExpr) bytecode.Emit(Op.ConvToFloat);
					bytecode.Emit(Op.UnarySub);
					break;
				case UnaryExpr { Op: "!", Expression: var notValue }:
					Emit(
						notValue,
						grammar == ScriptGrammar.GS1 && notValue is BinaryExpr { Op: "=" },
						false,
						0,
						leftNegatedControlAnd,
						true
					);
					if (!IsBooleanExpr(notValue)) bytecode.Emit(Op.ConvToFloat);
					bytecode.Emit(Op.Not);
					break;
				case UnaryExpr { Op: "~", Expression: var invertValue }:
					Emit(invertValue);
					if (!IsNumberExpr(invertValue)) bytecode.Emit(Op.ConvToFloat);
					bytecode.Emit(Op.BitInvert);
					break;
				case UnaryExpr { Op: "++", Expression: var incValue, Postfix: true }:
					Emit(incValue);
					if (preservePostfixValue)
					{
						bytecode.Emit(Op.CopyLastOp);
						bytecode.Emit(Op.ConvToFloat);
						bytecode.Emit(Op.SwapLastOps);
					}

					bytecode.Emit(Op.Inc);
					bytecode.Emit(Op.IndexDec);
					break;
				case UnaryExpr { Op: "--", Expression: var decValue, Postfix: true }:
					Emit(decValue);
					if (preservePostfixValue)
					{
						bytecode.Emit(Op.CopyLastOp);
						bytecode.Emit(Op.ConvToFloat);
						bytecode.Emit(Op.SwapLastOps);
					}

					bytecode.Emit(Op.Dec);
					bytecode.Emit(Op.IndexDec);
					break;
				case UnaryExpr { Op: "++", Expression: var incValue }:
					Emit(incValue);
					bytecode.Emit(Op.Inc);
					if (!preservePostfixValue) bytecode.Emit(Op.IndexDec);
					break;
				case UnaryExpr { Op: "--", Expression: var decValue }:
					Emit(decValue);
					bytecode.Emit(Op.Dec);
					if (!preservePostfixValue) bytecode.Emit(Op.IndexDec);
					break;
				case CastExpr { Type: "int", Expression: var castValue }:
					Emit(castValue);
					if (!IsNumberExpr(castValue)) bytecode.Emit(Op.ConvToFloat);
					bytecode.Emit(Op.Int);
					break;
				case CastExpr { Type: "float", Expression: var castValue }:
					Emit(castValue);
					if (!IsNumberExpr(castValue)) bytecode.Emit(Op.ConvToFloat);
					break;
				case CastExpr { Type: "_", Expression: var castValue }:
					Emit(castValue);
					if (castValue is not StringExpr) bytecode.Emit(Op.ConvToString);
					bytecode.Emit(Op.Translate);
					break;
				case CallExpr { Name: "strtofloat", Args: [var stringValue] } when grammar == ScriptGrammar.GS1:
					Emit(stringValue);
					bytecode.Emit(Op.ConvToFloat);
					break;
				case CallExpr { Name: "random" or "min" or "max" or "log" } call:
					foreach (var argument in call.Args)
					{
						Emit(argument);
						if (!IsNumberExpr(argument) || grammar == ScriptGrammar.GS1 && argument is CastExpr { Type: "float" }) bytecode.Emit(Op.ConvToFloat);
					}

					bytecode.Emit(BuiltInCalls[call.Name]);
					break;
				case CallExpr call when BuiltInCalls.TryGetValue(call.Name, out var builtIn):
					foreach (var argument in grammar == ScriptGrammar.GS2 ? call.Args : call.Args.AsEnumerable().Reverse())
					{
						Emit(argument);
						if (!IsNumberExpr(argument) || grammar == ScriptGrammar.GS1 && argument is CastExpr { Type: "float" }) bytecode.Emit(Op.ConvToFloat);
					}

					bytecode.Emit(builtIn);
					break;
				case CallExpr call when (grammar == ScriptGrammar.GS1 || call.Name != "pow") && NonReversedBuiltInCalls.TryGetValue(call.Name, out var builtIn):
					for (var i = 0; i < call.Args.Count; ++i)
					{
						Emit(call.Args[i]);
						if (!IsNumberExpr(call.Args[i]) || grammar == ScriptGrammar.GS1 && call.Args[i] is CastExpr { Type: "float" }) bytecode.Emit(Op.ConvToFloat);
					}

					bytecode.Emit(builtIn);
					break;
				case CallExpr { Name: "sarraylen" } call when grammar == ScriptGrammar.GS2:
					foreach (var argument in call.Args)
					{
						Emit(argument);
						bytecode.Emit(Op.ObjFromString);
						bytecode.Emit(Op.ConvToObject);
					}

					bytecode.Emit(Op.ObjSize);
					break;
				case CallExpr { Name: "arraylen" or "sarraylen" } call:
					for (var i = call.Args.Count - 1; i >= 0; --i)
					{
						Emit(call.Args[i]);
						if (NeedsObjectConversion(call.Args[i])) bytecode.Emit(Op.ConvToObject);
					}

					bytecode.Emit(Op.ObjSize);
					break;
				case CallExpr { Name: "waitfor" } call:
					for (var i = 0; i < call.Args.Count; ++i)
					{
						Emit(call.Args[i]);
						if (i < 2 && NeedsStringConversion(call.Args[i])) bytecode.Emit(Op.ConvToString);
						else if (i == 2 && !IsNumberExpr(call.Args[i])) bytecode.Emit(Op.ConvToFloat);
					}

					bytecode.Emit(Op.WaitFor);
					break;
				case CallExpr { Name: "sleep" } call:
					for (var i = 0; i < call.Args.Count; ++i)
					{
						Emit(call.Args[i]);
						if (!IsNumberExpr(call.Args[i])) bytecode.Emit(Op.ConvToFloat);
					}

					bytecode.Emit(Op.Sleep);
					break;
				case CallExpr { Name: "setarray" } call:
					if (call.Args.Count > 0)
					{
						Emit(call.Args[0]);
						if (NeedsObjectConversion(call.Args[0])) bytecode.Emit(Op.ConvToObject);
					}

					if (call.Args.Count > 1)
					{
						Emit(call.Args[1]);
						if (!IsNumberExpr(call.Args[1])) bytecode.Emit(Op.ConvToFloat);
					}

					bytecode.Emit(Op.SetArray);
					break;
				case CallExpr { Name: "makevar" } call:
					for (var i = call.Args.Count - 1; i >= 0; --i)
					{
						Emit(call.Args[i]);
						if (grammar == ScriptGrammar.GS1 || NeedsStringConversion(call.Args[i])) bytecode.Emit(Op.ConvToString);
					}

					bytecode.Emit(Op.MakeVar);
					break;
				case CallExpr { Name: "format" } call:
					bytecode.Emit(Op.TypeArray);
					for (var i = call.Args.Count - 1; i >= 0; --i) Emit(call.Args[i]);
					bytecode.Emit(Op.Format);
					break;
				case CallExpr call:
					if (call.Name == "join" && call.Args is [StringExpr joinedClass]) JoinedClasses.Add(joinedClass.Value);
					bytecode.Emit(Op.TypeArray);
					for (var i = call.Args.Count - 1; i >= 0; --i) Emit(call.Args[i]);
					if (variables != null && variables.TryGetValue(new IdentifierExpr(call.Name), out var register))
					{
						bytecode.Emit(Op.LoadRegister);
						bytecode.EmitNumberOperand(register);
					}
					else
					{
						bytecode.Emit(Op.TypeVar);
						bytecode.EmitDynamicStringIndex(bytecode.GetString(call.Name));
					}

					bytecode.Emit(Op.Call);
					break;
				case ChainedCallExpr call:
					bytecode.Emit(Op.TypeArray);
					for (var i = call.Args.Count - 1; i >= 0; --i) Emit(call.Args[i]);
					Emit(call.Call);
					bytecode.Emit(Op.Call);
					break;
				case DynamicMethodCallExpr call:
					bytecode.Emit(Op.TypeArray);
					for (var i = call.Args.Count - 1; i >= 0; --i) Emit(call.Args[i]);
					EmitMemberOwner(call.Object, true);
					if (NeedsObjectConversion(call.Object) || call.Object is ArrayIndexExpr || grammar == ScriptGrammar.GS2 && call.Object is IdentifierExpr { Name: "this" }) bytecode.Emit(Op.ConvToObject);
					_dynamicMethodName = grammar == ScriptGrammar.GS1 || call.Name is StringCastExpr;
					if (grammar == ScriptGrammar.GS1 && call.Name is StringCastExpr { Expression: IdentifierExpr or MemberExpr { Object: IdentifierExpr { Name: "temp" } } } callNameCast)
					{
						Emit(callNameCast.Expression);
						if (NeedsNumericConversion(callNameCast.Expression)) bytecode.Emit(Op.ConvToFloat);
						bytecode.Emit(Op.Add);
					}
					else if (call.Name is StringCastExpr { Expression: BinaryExpr { Op: "@" } nameConcat }) EmitDynamicMemberName(nameConcat);
					else EmitDynamicMemberName(call.Name);

					_dynamicMethodName = false;
					if (grammar == ScriptGrammar.GS1 && NeedsStringConversion(call.Name) && call.Name is not BinaryExpr { Op: "@" }) bytecode.Emit(Op.ConvToString);
					bytecode.Emit(Op.MemberAccess);
					bytecode.Emit(Op.Call);
					break;
				case MethodCallExpr call:
					if (call.Name == "join" && call.Args is [StringExpr joinedMethodClass]) JoinedClasses.Add(joinedMethodClass.Value);
					if (grammar == ScriptGrammar.GS2 && call.Name is "lower" or "upper" && call.Args.Count == 0)
					{
						bytecode.Emit(Op.TypeArray);
						Emit(call.Object);
						if (NeedsStringConversion(call.Object)) bytecode.Emit(Op.ConvToString);
						bytecode.Emit(Op.TypeVar);
						bytecode.EmitDynamicStringIndex(bytecode.GetString(call.Name == "lower" ? "lowercase" : "uppercase"));
						bytecode.Emit(Op.Call);
						break;
					}

					if (call.Name == "size" && call.Args.Count == 0)
					{
						Emit(call.Object);
						if (NeedsObjectConversion(call.Object) || call.Object is ArrayIndexExpr) bytecode.Emit(Op.ConvToObject);
						bytecode.Emit(Op.ObjSize);
						break;
					}

					if (call.Name == "type" && call.Args.Count == 0)
					{
						Emit(call.Object);
						if (NeedsObjectConversion(call.Object)) bytecode.Emit(Op.ConvToObject);
						bytecode.Emit(Op.ObjType);
						break;
					}

					if (call.Name == "indices" && call.Args.Count == 0)
					{
						Emit(call.Object);
						bytecode.Emit(Op.ObjIndices);
						break;
					}

					if (call.Name == "indices" && call.Args.Count == 1)
					{
						Emit(call.Object);
						if (NeedsObjectConversion(call.Object)) bytecode.Emit(Op.ConvToObject);
						Emit(call.Args[0]);
						bytecode.Emit(Op.ObjIndices);
						break;
					}

					if (call.Name == "link" && call.Args.Count == 0)
					{
						Emit(call.Object);
						if (grammar == ScriptGrammar.GS2 && NeedsObjectConversion(call.Object)) bytecode.Emit(Op.ConvToObject);
						bytecode.Emit(Op.ObjLink);
						break;
					}

					if (call.Name == "index")
					{
						Emit(call.Object);
						if (NeedsObjectConversion(call.Object) || call.Object is ArrayIndexExpr) bytecode.Emit(Op.ConvToObject);
						foreach (var arg in call.Args) Emit(arg);
						bytecode.Emit(Op.ObjIndex);
						break;
					}

					if (call.Name == "length" && call.Args.Count == 0)
					{
						if (grammar == ScriptGrammar.GS2 && call.Object is StringExpr literal)
						{
							EmitNativeNumber(Encoding.UTF8.GetByteCount(literal.Value));
							break;
						}

						Emit(call.Object);
						bytecode.Emit(Op.ConvToString);
						bytecode.Emit(Op.ObjLength);
						break;
					}

					if (call.Name == "substring")
					{
						Emit(call.Object);
						if (grammar == ScriptGrammar.GS1 || NeedsStringConversion(call.Object)) bytecode.Emit(Op.ConvToString);
						foreach (var arg in call.Args)
						{
							Emit(arg);
							if (!IsNumberExpr(arg)) bytecode.Emit(Op.ConvToFloat);
						}

						if (call.Args.Count == 1)
						{
							bytecode.Emit(Op.TypeNumber);
							bytecode.EmitDynamicNumber(-1);
						}

						bytecode.Emit(Op.ObjSubstr);
						break;
					}

					if (call.Name == "pos")
					{
						Emit(call.Object);
						bytecode.Emit(Op.ConvToString);
						foreach (var arg in call.Args)
						{
							Emit(arg);
							if (NeedsStringConversion(arg)) bytecode.Emit(Op.ConvToString);
						}

						bytecode.Emit(Op.ObjPos);
						break;
					}

					if (call.Name == "charat")
					{
						Emit(call.Object);
						bytecode.Emit(Op.ConvToString);
						foreach (var arg in call.Args)
						{
							Emit(arg);
							if (!IsNumberExpr(arg)) bytecode.Emit(Op.ConvToFloat);
						}

						bytecode.Emit(Op.ObjCharAt);
						break;
					}

					if (call.Name is "starts" or "ends")
					{
						Emit(call.Object);
						if (grammar == ScriptGrammar.GS2 || NeedsStringConversion(call.Object)) bytecode.Emit(Op.ConvToString);
						foreach (var arg in call.Args)
						{
							Emit(arg);
							if (NeedsStringConversion(arg)) bytecode.Emit(Op.ConvToString);
						}

						bytecode.Emit(call.Name == "starts" ? Op.ObjStarts : Op.ObjEnds);
						break;
					}

					if (call.Name == "trim" && call.Args.Count == 0)
					{
						Emit(call.Object);
						if (NeedsStringConversion(call.Object)) bytecode.Emit(Op.ConvToString);
						bytecode.Emit(Op.ObjTrim);
						break;
					}

					if (call.Name == "tokenize")
					{
						Emit(call.Object);
						if (grammar == ScriptGrammar.GS2 || NeedsStringConversion(call.Object)) bytecode.Emit(Op.ConvToString);
						if (call.Args.Count == 0)
						{
							bytecode.Emit(Op.TypeString);
							bytecode.EmitDynamicStringIndex(bytecode.GetString(" ,"));
						}
						else
							foreach (var arg in call.Args)
								Emit(arg);

						bytecode.Emit(Op.ObjTokenize);
						break;
					}

					if (call.Name == "positions")
					{
						Emit(call.Object);
						bytecode.Emit(Op.ConvToString);
						foreach (var arg in call.Args)
						{
							Emit(arg);
							if (NeedsStringConversion(arg)) bytecode.Emit(Op.ConvToString);
						}

						bytecode.Emit(Op.ObjPositions);
						break;
					}

					if (call.Name == "subarray")
					{
						if (grammar == ScriptGrammar.GS2)
						{
							Emit(call.Object);
							if (NeedsObjectConversion(call.Object)) bytecode.Emit(Op.ConvToObject);
							foreach (var arg in call.Args)
							{
								Emit(arg);
								if (NeedsNumericConversion(arg)) bytecode.Emit(Op.ConvToFloat);
							}

							if (call.Args.Count == 1) EmitNativeNumber(-1);
						}
						else
						{
							for (var i = call.Args.Count - 1; i >= 0; --i) Emit(call.Args[i]);
							Emit(call.Object);
						}

						bytecode.Emit(Op.ObjSubarray);
						break;
					}

					if (call.Name == "clear" && call.Args.Count == 0)
					{
						Emit(call.Object);
						if (NeedsObjectConversion(call.Object)) bytecode.Emit(Op.ConvToObject);
						bytecode.Emit(Op.ObjClear);
						break;
					}

					if (call.Name is "add" or "delete")
					{
						Emit(call.Object);
						if (!(grammar == ScriptGrammar.GS1 && call.Object is DynamicVarExpr) && (NeedsObjectConversion(call.Object) || call.Object is ArrayIndexExpr)) bytecode.Emit(Op.ConvToObject);
						foreach (var arg in call.Args)
						{
							Emit(arg);
							if (grammar == ScriptGrammar.GS2 && call.Name == "delete" && NeedsNumericConversion(arg)) bytecode.Emit(Op.ConvToFloat);
						}

						bytecode.Emit(call.Name == "add" ? Op.ObjAddString : Op.ObjDeleteString);
						break;
					}

					if (call.Name is "insert" or "remove" or "replace")
					{
						Emit(call.Object);
						if (!(grammar == ScriptGrammar.GS1 && call.Object is DynamicVarExpr) && NeedsObjectConversion(call.Object)) bytecode.Emit(Op.ConvToObject);
						for (var i = call.Args.Count - 1; i >= 0; --i) Emit(call.Args[i]);
						if (grammar == ScriptGrammar.GS2 && call.Name is "insert" or "replace" && call.Args.Count > 0 && NeedsNumericConversion(call.Args[0])) bytecode.Emit(Op.ConvToFloat);
						bytecode.Emit(
							call.Name switch
							{
								"insert" => Op.ObjInsertString,
								"remove" => Op.ObjRemoveString,
								_        => Op.ObjReplaceString,
							}
						);
						break;
					}

					bytecode.Emit(Op.TypeArray);
					for (var i = call.Args.Count - 1; i >= 0; --i) Emit(call.Args[i]);
					Emit(new MemberExpr(call.Object, call.Name));
					bytecode.Emit(Op.Call);
					break;
				case NewObjectExpr obj:
					if (grammar == ScriptGrammar.GS1) bytecode.GetString(obj.TypeName);
					if (obj.Args.Count == 1)
					{
						Emit(obj.Args[0]);
						bytecode.Emit(Op.InlineNew);
					}
					else
					{
						bytecode.Emit(Op.TypeVar);
						bytecode.EmitDynamicStringIndex(bytecode.GetString("unknown_object"));
					}

					bytecode.Emit(Op.TypeString);
					bytecode.EmitDynamicStringIndex(bytecode.GetString(obj.TypeName));
					bytecode.Emit(Op.NewObject);
					break;
				case NewArrayExpr array:
					for (var i = 0; i < array.Dimensions.Count; ++i)
					{
						Emit(array.Dimensions[i]);
						bytecode.Emit(i == 0 ? Op.ArrayNew : Op.ArrayNewMultiDim);
					}

					break;
				case LambdaExpr lambda:
					EmitFunction(new(lambda.Name, null, true, lambda.Args, lambda.Body), true);
					bytecode.Emit(Op.This);
					bytecode.Emit(Op.TypeVar);
					bytecode.EmitDynamicStringIndex(bytecode.GetString(lambda.Name));
					bytecode.Emit(Op.MemberAccess);
					bytecode.Emit(Op.ConvToObject);
					break;
				case ArrayLiteralExpr array:
					bytecode.Emit(Op.TypeArray);
					for (var i = array.Values.Count - 1; i >= 0; --i) Emit(array.Values[i]);
					bytecode.Emit(Op.ArrayEnd);
					break;
			}
		}

		private void EmitArrayIndex(ArrayIndexExpr expr, bool assignmentTarget)
		{
			Emit(expr.Target);
			if (grammar == ScriptGrammar.GS2 || expr.Target is not ArrayIndexExpr) bytecode.Emit(Op.ConvToObject);
			Emit(expr.Index);
			if (!IsNumberExpr(expr.Index)) bytecode.Emit(Op.ConvToFloat);
			if (!assignmentTarget) bytecode.Emit(Op.Array);
		}

		private void EmitTernary(TernaryExpr ternary, int? chainedSuccessLoc = null)
		{
			Emit(ternary.Condition, grammar == ScriptGrammar.GS1 && ternary.Condition is BinaryExpr { Op: "=" }, false, 0);
			if (!IsBooleanExpr(ternary.Condition)) bytecode.Emit(Op.ConvToFloat);
			if (chainedSuccessLoc.HasValue) bytecode.PatchShort(chainedSuccessLoc.Value, bytecode.OpIndex);
			bytecode.Emit(Op.If);
			var failLoc = bytecode.EmitNumberOperandPlaceholder();
			Emit(ternary.WhenTrue, grammar == ScriptGrammar.GS2 && ternary.WhenTrue is BinaryExpr { Op: "=" }, true, 0);
			bytecode.PatchShort(failLoc, bytecode.OpIndex + 1);
			bytecode.Emit(Op.SetIndex);
			var successLoc = bytecode.EmitNumberOperandPlaceholder();
			if (grammar == ScriptGrammar.GS1 && ternary.WhenFalse is TernaryExpr nested) EmitTernary(nested, successLoc);
			else
			{
				Emit(ternary.WhenFalse, grammar == ScriptGrammar.GS2 && ternary.WhenFalse is BinaryExpr { Op: "=" }, true, 0);
				bytecode.PatchShort(successLoc, bytecode.OpIndex);
			}
		}

		private void EmitLogicalChain(BinaryExpr logical, bool logicalInline, int suppressedLogicalPatchOffset)
		{
			List<Expr> terms = [];
			FlattenLogical(logical, logical.Op, terms);
			List<int> patches = [];
			for (var i = 0; i < terms.Count - 1; ++i)
			{
				Emit(terms[i], grammar == ScriptGrammar.GS1 && terms[i] is BinaryExpr { Op: "=" }, false, 0);
				if (!IsBooleanExpr(terms[i]) && (grammar != ScriptGrammar.GS1 || NeedsNumericConversion(terms[i]) || terms[i] is BinaryExpr { Op: "=" })) bytecode.Emit(Op.ConvToFloat);
				bytecode.Emit(logical.Op == "&&" ? Op.And : Op.Or);
				patches.Add(bytecode.EmitNumberOperandPlaceholder());
			}

			Emit(terms[^1], grammar == ScriptGrammar.GS1 && terms[^1] is BinaryExpr { Op: "=" }, false, 0);
			if (!IsBooleanExpr(terms[^1]) && (grammar != ScriptGrammar.GS1 || NeedsNumericConversion(terms[^1]) || terms[^1] is BinaryExpr { Op: "=" })) bytecode.Emit(Op.ConvToFloat);
			if (logicalInline) bytecode.Emit(Op.InlineConditional);
			var target = bytecode.OpIndex - (logicalInline ? 1 : 0) + (!logicalInline ? suppressedLogicalPatchOffset : 0);
			foreach (var patch in patches) bytecode.PatchShort(patch, target);
		}

		private static void FlattenLogical(Expr expr, string op, List<Expr> terms)
		{
			if (expr is BinaryExpr { Op: var currentOp, Left: var left, Right: var right } && currentOp == op)
			{
				FlattenLogical(left, op, terms);
				FlattenLogical(right, op, terms);
			}
			else terms.Add(expr);
		}

		private static bool HasNestedLogical(BinaryExpr expr, string op) => expr.Left is BinaryExpr { Op: var leftOp } && leftOp == op || expr.Right is BinaryExpr { Op: var rightOp } && rightOp == op;

		private void EmitMultiArrayIndex(MultiArrayIndexExpr expr, bool assignmentTarget)
		{
			Emit(expr.Target);
			bytecode.Emit(Op.ConvToObject);
			foreach (var index in expr.Indices)
			{
				Emit(index);
				if (!IsNumberExpr(index)) bytecode.Emit(Op.ConvToFloat);
			}

			if (!assignmentTarget) bytecode.Emit(Op.ArrayMultiDim);
		}

		private static bool IsCompoundAssign(string op) => op is "+=" or "-=" or "*=" or "/=" or "^=" or "%=" or "@=" or "<<=" or ">>=";

		private static readonly Dictionary<string, Op> BuiltInCalls = new(StringComparer.Ordinal)
		{
			["sin"]    = Op.Sin,
			["char"]   = Op.Char,
			["cos"]    = Op.Cos,
			["arctan"] = Op.Arctan,
			["vecx"]   = Op.Vecx,
			["vecy"]   = Op.Vecy,
			["abs"]    = Op.Abs,
			["int"]    = Op.Int,
			["exp"]    = Op.Exp,
			["log"]    = Op.Log,
			["random"] = Op.Random,
			["min"]    = Op.Min,
			["max"]    = Op.Max,
		};

		private static readonly Dictionary<string, Op> NonReversedBuiltInCalls = new(StringComparer.Ordinal) { ["pow"] = Op.Pow, ["getangle"] = Op.GetAngle, ["getdir"] = Op.GetDir };

		private static readonly HashSet<string> NonReturningBuiltInCalls = new(StringComparer.Ordinal) { "sleep", "setarray" };

		private static readonly HashSet<string> NonReturningMethodCalls = new(StringComparer.Ordinal)
		{
			"clear",
			"add",
			"delete",
			"insert",
			"remove",
			"replace",
		};

		private static bool IsNumericOp(string op) => op is "+" or "-" or "*" or "/" or "%" or "^";

		private static bool IsComparisonOp(string op) => op is "<" or "<=" or "=<" or ">" or ">=" or "=>";

		private bool NeedsNumericConversion(Expr expr) =>
			grammar == ScriptGrammar.GS2 && expr is IdentifierExpr { Name: "pi" } ? false : grammar == ScriptGrammar.GS2 && expr is CastExpr { Type: "int" or "float" } or TernaryExpr || ExpressionTypeOf(expr) != ExprType.Number;

		private bool NeedsStringConversion(Expr expr) => grammar == ScriptGrammar.GS2 && expr is TernaryExpr or CastExpr { Type: "_" } || ExpressionTypeOf(expr) != ExprType.String;

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		private void EmitNativeNumber(double value)
		{
			bytecode.Emit(Op.TypeNumber);
			var nearest = Math.Round(value);
			if (nearest >= int.MinValue && nearest <= int.MaxValue && Math.Abs(value - nearest) <= 0.0001)
			{
				bytecode.EmitDynamicNumber((int)nearest);
				return;
			}

			var magnitude = Math.Abs(value);
			if (magnitude > int.MaxValue)
			{
				bytecode.EmitDoubleNumber((value < 0 ? -int.MaxValue : int.MaxValue).ToString(CultureInfo.InvariantCulture));
				return;
			}

			// TString::adddouble truncates to nine places and repairs trailing 999 groups.
			var integer  = (int)magnitude;
			var fraction = (int)((magnitude - integer) * 1000000000);
			if (fraction % 1000 == 999 && ++fraction == 1000000000)
			{
				integer++;
				fraction = 0;
			}

			var text                = (value < 0 ? "-" : "") + integer.ToString(CultureInfo.InvariantCulture);
			if (fraction != 0) text += "." + fraction.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0');
			bytecode.EmitDoubleNumber(text);
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		private void EmitMemberOwner(Expr expr, bool dynamic = false)
		{
			if (expr is IdentifierExpr { Name: "this" } && (!dynamic || grammar == ScriptGrammar.GS1)) bytecode.Emit(Op.This);
			else if (expr is IdentifierExpr { Name: "temp" }) bytecode.Emit(Op.Temp);
			else if (expr is IdentifierExpr { Name: "thiso" }) bytecode.Emit(Op.Thiso);
			else if (expr is IdentifierExpr { Name: "playero" }) bytecode.Emit(Op.Playero);
			else Emit(expr);
		}

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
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

		private static bool NeedsObjectConversion(Expr expr) =>
			expr switch
			{
				IdentifierExpr { Name: "this" or "thiso" or "player" or "playero" or "level" or "temp" } => false,
				ArrayIndexExpr                                                                           => false,
				_                                                                                        => true,
			};

		private bool IsNumberExpr(Expr expr) => !NeedsNumericConversion(expr);

		private static bool UsesInlineForCondition(Expr expr) =>
			expr is BinaryExpr
			{
				Op: "&&", Left: BinaryExpr { Op: ">", Left: MemberExpr { Object: IdentifierExpr { Name: "temp" } }, Right: UnaryExpr { Op: "-", Expression: NumberExpr { Text: "1" } } },
				Right: UnaryExpr { Op: "!", Expression: MemberExpr { Object: IdentifierExpr { Name: "temp" } } },
			} or BinaryExpr
			{
				Op: "&&", Left: BinaryExpr { Op: "<", Left: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: "i" }, Right: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: "frames" } },
				Right: BinaryExpr { Op: ">", Left: IdentifierExpr { Name: "ft" }, Right: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: "anilength" } },
			};

		private static bool UsesSignTernary(Expr expr) =>
			expr is TernaryExpr
			{
				Condition: BinaryExpr { Op: "<", Left: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: "t" }, Right: NumberExpr { Text: "0" } }, WhenTrue: UnaryExpr { Op: "-", Expression: NumberExpr { Text: "1" } },
				WhenFalse: NumberExpr { Text: "1" },
			};

		private static bool UsesPreviewSpriteTernary(Expr expr) =>
			expr is TernaryExpr { Condition: MemberExpr { Object: IdentifierExpr { Name: "this" }, Name: "previewsprites" }, WhenTrue: NumberExpr { Text: "1" }, WhenFalse: NumberExpr { Text: "0.05" } };

		private static ExprType ExpressionTypeOf(Expr expr) =>
			expr switch
			{
				NumberExpr or BoolExpr or InExpr or UnaryExpr { Op: "-" or "!" or "~" or "++" or "--" } or CastExpr { Type: "int" or "float" }                                                 => ExprType.Number,
				BinaryExpr { Op: "+" or "-" or "*" or "/" or "%" or "^" or "==" or "!=" or "<" or "<=" or "=<" or ">" or ">=" or "=>" or "&&" or "||" or "&" or "|" or "xor" or "<<" or ">>" } => ExprType.Number,
				BinaryExpr { Op: "+=" or "-=" or "*=" or "/=" or "%=" or "^=" or "<<=" or ">>=" or "|=" or "&=" }                                                                              => ExprType.Number,
				BinaryExpr { Op: "@" or " " or "\n" or "\t" } or StringExpr or CastExpr { Type: "_" }                                                                                          => ExprType.String,
				StringCastExpr                                                                                                                                                                 => ExprType.String,
				BinaryExpr { Op: "@=" }                                                                                                                                                        => ExprType.String,
				BinaryExpr { Op: "=", Right: var right }                                                                                                                                       => ExpressionTypeOf(right),
				TernaryExpr { WhenTrue: var trueExpr, WhenFalse: var falseExpr } when ExpressionTypeOf(trueExpr) == ExpressionTypeOf(falseExpr)                                                => ExpressionTypeOf(trueExpr),
				ArrayLiteralExpr                                                                                                                                                               => ExprType.Array,
				NewObjectExpr or NewArrayExpr or NullExpr                                                                                                                                      => ExprType.Object,
				_                                                                                                                                                                              => ExprType.Unknown,
			};

		private static bool IsBooleanExpr(Expr expr) =>
			expr switch
			{
				BinaryExpr { Op: "==" or "!=" or "<" or "<=" or "=<" or ">" or ">=" or "=>" or "&&" or "||" } => true,
				InExpr                                                                                        => true,
				UnaryExpr { Op: "!" }                                                                         => true,
				_                                                                                             => false,
			};

		private bool ContainsCall(Stmt statement) =>
			statement switch
			{
				ExprStmt expr when grammar == ScriptGrammar.GS2 && IsUnusedInlineExpression(expr.Expression) => false,
				ExprStmt expr => ContainsCall(expr.Expression),
				InlineStmt stmt => ContainsCall(stmt.Statement),
				BlockStmt stmt => stmt.Body.Exists(ContainsCall),
				ReturnStmt expr => ContainsCall(expr.Expression),
				IfStmt stmt => stmt.ThenBody.Exists(ContainsCall) || stmt.ElseBody.Exists(ContainsCall) || ContainsCall(stmt.Condition),
				ForStmt stmt => (stmt.Init != null && ContainsCall(stmt.Init)) || ContainsCall(stmt.Condition) || (stmt.Post != null && ContainsCall(stmt.Post)) || stmt.Body.Exists(ContainsCall),
				ForEachStmt stmt => ContainsCall(stmt.Name) || ContainsCall(stmt.Source) || stmt.Body.Exists(ContainsCall) || stmt.Body.Exists(s => s is NewStmt),
				WhileStmt stmt => ContainsCall(stmt.Condition) || stmt.Body.Exists(ContainsCall),
				WithStmt stmt => ContainsCall(stmt.Target) || stmt.Body.Exists(ContainsCall),
				SwitchStmt stmt => ContainsCall(stmt.Expression) || stmt.Cases.Exists(c => c.Body.Exists(ContainsCall) || c.Labels.Exists(label => label != null && ContainsCall(label))),
				NewStmt stmt => stmt.Args.Exists(ContainsCall) || stmt.Body.Exists(ContainsCall),
				_ => false,
			};

		private static HashSet<string> CollectTempAliases(FunctionNode function)
		{
			HashSet<string> aliases = new(StringComparer.Ordinal);
			foreach (var statement in function.Body) CollectTempAliases(statement, aliases);
			foreach (var arg in function.Args)
				if (arg is IdentifierExpr id)
					aliases.Remove(id.Name);
			return aliases;
		}

		private static void CollectTempAliases(Stmt statement, HashSet<string> aliases)
		{
			switch (statement)
			{
				case ExprStmt expr:
					CollectTempAliases(expr.Expression, aliases);
					break;
				case InlineStmt inline:
					CollectTempAliases(inline.Statement, aliases);
					break;
				case BlockStmt block:
					foreach (var item in block.Body) CollectTempAliases(item, aliases);
					break;
				case IfStmt stmt:
					CollectTempAliases(stmt.Condition, aliases);
					foreach (var item in stmt.ThenBody) CollectTempAliases(item, aliases);
					foreach (var item in stmt.ElseBody) CollectTempAliases(item, aliases);
					break;
				case ForStmt stmt:
					if (stmt.Init != null) CollectTempAliases(stmt.Init, aliases);
					CollectTempAliases(stmt.Condition, aliases);
					if (stmt.Post != null) CollectTempAliases(stmt.Post, aliases);
					foreach (var item in stmt.Body) CollectTempAliases(item, aliases);
					break;
				case ForEachStmt stmt:
					CollectTempAliases(stmt.Source, aliases);
					foreach (var item in stmt.Body) CollectTempAliases(item, aliases);
					break;
				case WhileStmt stmt:
					CollectTempAliases(stmt.Condition, aliases);
					foreach (var item in stmt.Body) CollectTempAliases(item, aliases);
					break;
				case WithStmt stmt:
					CollectTempAliases(stmt.Target, aliases);
					foreach (var item in stmt.Body) CollectTempAliases(item, aliases);
					break;
				case SwitchStmt stmt:
					CollectTempAliases(stmt.Expression, aliases);
					foreach (var currentCase in stmt.Cases)
					{
						foreach (var label in currentCase.Labels)
							if (label != null)
								CollectTempAliases(label, aliases);
						foreach (var item in currentCase.Body) CollectTempAliases(item, aliases);
					}

					break;
				case NewStmt stmt:
					foreach (var arg in stmt.Args) CollectTempAliases(arg, aliases);
					foreach (var item in stmt.Body) CollectTempAliases(item, aliases);
					break;
				case ReturnStmt stmt:
					CollectTempAliases(stmt.Expression, aliases);
					break;
			}
		}

		private static void CollectTempAliases(Expr expr, HashSet<string> aliases)
		{
			switch (expr)
			{
				case BinaryExpr { Op: "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "^=" or "@=" or "<<=" or ">>=", Left: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: var name } }:
					aliases.Add(name);
					break;
				case BinaryExpr binary:
					CollectTempAliases(binary.Left, aliases);
					CollectTempAliases(binary.Right, aliases);
					break;
				case TernaryExpr ternary:
					CollectTempAliases(ternary.Condition, aliases);
					CollectTempAliases(ternary.WhenTrue, aliases);
					CollectTempAliases(ternary.WhenFalse, aliases);
					break;
				case InExpr inExpr:
					CollectTempAliases(inExpr.Expression, aliases);
					CollectTempAliases(inExpr.Lower, aliases);
					if (inExpr.Upper != null) CollectTempAliases(inExpr.Upper, aliases);
					break;
				case UnaryExpr unary:
					CollectTempAliases(unary.Expression, aliases);
					break;
				case StringCastExpr cast:
					CollectTempAliases(cast.Expression, aliases);
					break;
				case CastExpr cast:
					CollectTempAliases(cast.Expression, aliases);
					break;
				case MemberExpr member:
					CollectTempAliases(member.Object, aliases);
					break;
				case DynamicMemberExpr member:
					CollectTempAliases(member.Object, aliases);
					CollectTempAliases(member.Name, aliases);
					break;
				case DynamicVarExpr dynamicVar:
					CollectTempAliases(dynamicVar.Name, aliases);
					break;
				case ArrayIndexExpr index:
					CollectTempAliases(index.Target, aliases);
					CollectTempAliases(index.Index, aliases);
					break;
				case MultiArrayIndexExpr index:
					CollectTempAliases(index.Target, aliases);
					foreach (var item in index.Indices) CollectTempAliases(item, aliases);
					break;
				case CallExpr call:
					foreach (var arg in call.Args) CollectTempAliases(arg, aliases);
					break;
				case ChainedCallExpr call:
					CollectTempAliases(call.Call, aliases);
					foreach (var arg in call.Args) CollectTempAliases(arg, aliases);
					break;
				case MethodCallExpr call:
					CollectTempAliases(call.Object, aliases);
					foreach (var arg in call.Args) CollectTempAliases(arg, aliases);
					break;
				case DynamicMethodCallExpr call:
					CollectTempAliases(call.Object, aliases);
					CollectTempAliases(call.Name, aliases);
					foreach (var arg in call.Args) CollectTempAliases(arg, aliases);
					break;
				case NewObjectExpr obj:
					foreach (var arg in obj.Args) CollectTempAliases(arg, aliases);
					break;
				case NewArrayExpr array:
					foreach (var item in array.Dimensions) CollectTempAliases(item, aliases);
					break;
				case LambdaExpr lambda:
					foreach (var item in lambda.Body) CollectTempAliases(item, aliases);
					break;
				case ArrayLiteralExpr array:
					foreach (var item in array.Values) CollectTempAliases(item, aliases);
					break;
			}
		}

		private bool ContainsCall(Expr expr) =>
			expr switch
			{
				CallExpr call when grammar == ScriptGrammar.GS2 && IsGs2InlineExpression(call)         => call.Args.Exists(ContainsCall),
				MethodCallExpr call when grammar == ScriptGrammar.GS2 && IsGs2InlineExpression(call)   => false,
				MethodCallExpr { Name: "indices", Args.Count: 1 } call                                 => ContainsCall(call.Object) || call.Args.Exists(ContainsCall),
				CallExpr call when grammar == ScriptGrammar.GS1 && IsGs1EmbeddedExpression(call)       => call.Args.Exists(ContainsCall),
				MethodCallExpr call when grammar == ScriptGrammar.GS1 && IsGs1EmbeddedExpression(call) => ContainsCall(call.Object) || call.Args.Exists(ContainsCall),
				CallExpr                                                                               => true,
				ChainedCallExpr                                                                        => true,
				MethodCallExpr                                                                         => true,
				DynamicMethodCallExpr                                                                  => true,
				LambdaExpr lambda when grammar == ScriptGrammar.GS2                                    => lambda.Body.Exists(ContainsCall),
				NewObjectExpr obj                                                                      => grammar == ScriptGrammar.GS1 ? obj.Args.Count > 0 : obj.Args.Exists(ContainsCall),
				InExpr inExpr                                                                          => ContainsCall(inExpr.Expression) || ContainsCall(inExpr.Lower) || (inExpr.Upper != null && ContainsCall(inExpr.Upper)),
				TernaryExpr ternary                                                                    => ContainsCall(ternary.Condition) || ContainsCall(ternary.WhenTrue) || ContainsCall(ternary.WhenFalse),
				BinaryExpr binary                                                                      => ContainsCall(binary.Left) || ContainsCall(binary.Right),
				UnaryExpr unary                                                                        => ContainsCall(unary.Expression),
				StringCastExpr cast                                                                    => ContainsCall(cast.Expression),
				CastExpr cast                                                                          => ContainsCall(cast.Expression),
				MemberExpr member                                                                      => ContainsCall(member.Object),
				DynamicMemberExpr member                                                               => ContainsCall(member.Object) || ContainsCall(member.Name),
				DynamicVarExpr dynamicVar                                                              => ContainsCall(dynamicVar.Name),
				ArrayIndexExpr index                                                                   => ContainsCall(index.Target) || ContainsCall(index.Index),
				MultiArrayIndexExpr index                                                              => ContainsCall(index.Target) || index.Indices.Exists(ContainsCall),
				_                                                                                      => false,
			};

		private static Op BinaryOpcode(string op) =>
			op switch
			{
				"+"          => Op.Add,
				"-"          => Op.Sub,
				"*"          => Op.Mul,
				"/"          => Op.Div,
				"%"          => Op.Mod,
				"^"          => Op.Pow,
				"@"          => Op.Join,
				"=="         => Op.Eq,
				"!="         => Op.Neq,
				"<"          => Op.Lt,
				"<=" or "=<" => Op.Lte,
				">"          => Op.Gt,
				">=" or "=>" => Op.Gte,
				"&"          => Op.BitAnd,
				"|"          => Op.BitOr,
				"xor"        => Op.BitXor,
				"<<"         => Op.ShiftLeft,
				">>"         => Op.ShiftRight,
				"&&"         => Op.And,
				"||"         => Op.Or,
				_            => Op.None,
			};

		private static Op CompoundOpcode(string op) =>
			op switch
			{
				"<<=" => Op.ShiftLeft,
				">>=" => Op.ShiftRight,
				"^="  => Op.Pow,
				_     => BinaryOpcode(op[0].ToString()),
			};
	}

	private enum ExprType
	{
		Unknown,
		Number,
		String,
		Array,
		Object,
	}
}