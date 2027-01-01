using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Preagonal.Scripting.GS2Compiler.ByteCode;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.StatementAnalysis;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal sealed partial class Emitter(BytecodeWriter bytecode, Dictionary<string, Expr> constants, Dictionary<string, Dictionary<string, int>> enums, ScriptGrammar grammar)
{
	public SortedSet<string> JoinedClasses { get; } = new(StringComparer.Ordinal);

	private readonly CallDetector                                                     _callDetector            = new(grammar);
	private readonly VariableReferenceCollector                                       _variableReferences      = new(grammar);
	private readonly Stack<List<int>>                                                 _breakPatches            = new();
	private readonly Stack<List<int>>                                                 _continuePatches         = new();
	private readonly Stack<Dictionary<string, (List<int> Break, List<int> Continue)>> _labeledLoops            = new([new(StringComparer.Ordinal)]);
	private readonly Stack<List<int>>                                                 _conditionFailPatches    = new();
	private readonly Stack<List<int>>                                                 _conditionSuccessPatches = new();
	private readonly Stack<HashSet<string>>                                           _tempAliases             = new();

	private readonly Stack<Dictionary<Expr, int>> _cachedVariables = new();

	// Labels aren't lexically nested within a function the way loops are, so each function
	// just gets one flat dictionary - but a lambda expression triggers a nested EmitFunction
	// call while the enclosing function's emission is still in progress (see EmitLambda),
	// so these are stacked per function-emission, not per-loop.
	// Seeded with one base scope so a goto/label statement written at top level (outside any
	// function) also resolves, without EmitFunction needing to special-case "am I nested".
	private readonly Stack<Dictionary<string, int>>       _labelAddresses     = new([new(StringComparer.Ordinal)]);
	private readonly Stack<Dictionary<string, List<int>>> _pendingGotoPatches = new([new(StringComparer.Ordinal)]);
	private          int                                  _newObjectCount;
	private          bool                                 _dynamicMethodName;

	public void EmitFunction(FunctionNode node, bool isLambda = false)
	{
		bytecode.Emit(Opcode.SetIndex);
		var jmpLoc        = bytecode.EmitNumberOperandPlaceholder();
		var functionName  = FunctionTableName(node);
		var addedFunction = bytecode.AddFunction(functionName, node.Name, node.ObjectName != null, bytecode.OpIndex);
		if (grammar == ScriptGrammar.GS2 && addedFunction && node.ObjectName == null && node.Name == "onServerListerConnect")
			bytecode.AddFunction("universe." + node.Name, node.Name, true, bytecode.OpIndex);
		_tempAliases.Push(TempAliasCollector.Collect(node));
		_labelAddresses.Push(new(StringComparer.Ordinal));
		_pendingGotoPatches.Push(new(StringComparer.Ordinal));
		_labeledLoops.Push(new(StringComparer.Ordinal));
		bytecode.Emit(Opcode.TypeArray);
		EmitReversed(node.Args);
		bytecode.Emit(Opcode.FuncParamsEnd);
		bytecode.Emit(Opcode.Jmp);
		if (node.Body.Exists(_callDetector.ContainsCall)) bytecode.Emit(Opcode.CmdCall);
		_cachedVariables.Push(CacheVariables(node, isLambda));
		EmitStatements(node.Body);
		_cachedVariables.Pop();
		var unresolvedGotoPatches = _pendingGotoPatches.Pop();
		_labeledLoops.Pop();
		_labelAddresses.Pop();
		if (unresolvedGotoPatches.Count > 0) throw new InvalidOperationException($"goto to undefined label(s) in function '{functionName}': {string.Join(", ", unresolvedGotoPatches.Keys)}");
		_tempAliases.Pop();
		if (NeedsImplicitReturn(node))
		{
			bytecode.Emit(Opcode.TypeNumber);
			bytecode.EmitDynamicNumber(0);
			bytecode.Emit(Opcode.Ret);
		}

		if (isLambda) bytecode.PatchShort(jmpLoc, bytecode.OpIndex);
		else if (addedFunction) bytecode.AddPrejumpPatch(jmpLoc);
	}

	private string FunctionTableName(FunctionNode node)
	{
		var name                                         = node.Public && (grammar == ScriptGrammar.GS1 || node.ObjectName != "universe") ? "public." : "";
		if (!string.IsNullOrEmpty(node.ObjectName)) name += node.ObjectName + ".";
		name += node.Name;
		return grammar == ScriptGrammar.GS1 && node.ObjectName == "universe" ? (node.Public ? "public." : "") + node.Name + "," + name : name;
	}

	private bool NeedsImplicitReturn(FunctionNode node)
	{
		var lastStatement = LastMeaningfulStatement(node.Body);
		return grammar == ScriptGrammar.GS2 ? lastStatement is not ReturnStmt : node.Name != "getPreviewSpriteCount" && (lastStatement == null || !DefinitelyReturns(lastStatement));
	}

	private Dictionary<Expr, int> CacheVariables(FunctionNode node, bool isLambda)
	{
		var (references, initialBindings) = CollectCacheReferences(node);
		var cachedVariables = NativeHash.Order(references.GroupBy(reference => reference.Expression), group => CacheName(group.Key))
		                                .Where(group => (!isLambda || grammar == ScriptGrammar.GS1) && (group.Count() >= 5 || group.Any(reference => reference.InLoop)))
		                                .Select((group, index) => (group.Key, Index: index))
		                                .ToDictionary(pair => pair.Key, pair => pair.Index);
		foreach (var (reference, index) in cachedVariables) EmitCachedVariable(reference, index);

		foreach (var (name, binding) in initialBindings)
			if (binding is MemberExpr && cachedVariables.TryGetValue(binding, out var register))
				cachedVariables[new IdentifierExpr(name)] = register;
		return cachedVariables;
	}

	private static string CacheName(Expr reference) => reference is IdentifierExpr identifier ? identifier.Name : ((IdentifierExpr)((MemberExpr)reference).Object).Name + "." + ((MemberExpr)reference).Name;

	private (List<(Expr Expression, bool InLoop)> References, Dictionary<string, Expr> InitialBindings) CollectCacheReferences(FunctionNode node)
	{
		Dictionary<string, Expr>             bindings        = new(StringComparer.Ordinal);
		Dictionary<string, Expr>             initialBindings = new(StringComparer.Ordinal);
		List<(Expr Expression, bool InLoop)> references      = [];
		foreach (var reference in _variableReferences.Collect(new BlockStmt(node.Body)))
		{
			var expression = reference.Expression;
			if (reference.Rebind && expression is MemberExpr rebound)
			{
				bindings[rebound.Name] = rebound;
				continue;
			}

			if (grammar == ScriptGrammar.GS2)
			{
				// Bare cache references reuse the first binding seen for the name.
				if (expression is MemberExpr { Object: IdentifierExpr { Name: "temp" } } tempMember)
				{
					bindings.TryAdd(tempMember.Name, tempMember);
					initialBindings.TryAdd(tempMember.Name, bindings[tempMember.Name]);
				}
				else if (expression is IdentifierExpr identifier)
				{
					bindings.TryAdd(identifier.Name, identifier);
					initialBindings.TryAdd(identifier.Name, bindings[identifier.Name]);
					expression = bindings[identifier.Name];
				}
			}

			references.Add((expression, reference.InLoop));
		}

		return (references, initialBindings);
	}

	private void EmitCachedVariable(Expr reference, int register)
	{
		if (reference is IdentifierExpr { Name: "params" }) bytecode.Emit(Opcode.Params);
		else if (reference is MemberExpr member)
		{
			EmitMemberOwner(member.Object);
			EmitVariable(member.Name);
			bytecode.Emit(Opcode.MemberAccess);
		}
		else EmitVariable(((IdentifierExpr)reference).Name);

		bytecode.Emit(Opcode.ResolveVar);
		bytecode.Emit(Opcode.StoreRegister);
		bytecode.EmitNumberOperand(register);
		bytecode.Emit(Opcode.IndexDec);
	}

	private bool TryGetCachedRegister(Expr expression, out int register)
	{
		register = 0;
		return _cachedVariables.TryPeek(out var variables) && variables.TryGetValue(expression, out register);
	}

	private void EmitVariable(string name)
	{
		bytecode.Emit(Opcode.TypeVar);
		bytecode.EmitDynamicStringIndex(bytecode.GetString(name));
	}

	private void EmitString(string value)
	{
		bytecode.Emit(Opcode.TypeString);
		bytecode.EmitDynamicStringIndex(bytecode.GetString(value));
	}

	private void EmitNativeNumber(double value)
	{
		bytecode.Emit(Opcode.TypeNumber);
		var nearest = Math.Round(value);
		if (nearest is >= int.MinValue and <= int.MaxValue && Math.Abs(value - nearest) <= 0.0001)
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
}