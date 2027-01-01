using System;
using System.Collections.Generic;
using Preagonal.Scripting.GS2Compiler.ByteCode;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal static class BuiltInFunctions
{
	public static readonly Dictionary<string, Op> BuiltInCalls = new(StringComparer.Ordinal)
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

	public static readonly Dictionary<string, Op> NonReversedBuiltInCalls = new(StringComparer.Ordinal) { ["pow"] = Op.Pow, ["getangle"] = Op.GetAngle, ["getdir"] = Op.GetDir };

	public static readonly HashSet<string> NonReturningBuiltInCalls = new(StringComparer.Ordinal) { "sleep", "setarray" };

	public static readonly HashSet<string> NonReturningMethodCalls = new(StringComparer.Ordinal)
	{
		"clear",
		"add",
		"delete",
		"insert",
		"remove",
		"replace",
	};
}