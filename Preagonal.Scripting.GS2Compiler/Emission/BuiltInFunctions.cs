using System;
using System.Collections.Generic;
using Preagonal.Scripting.GS2Compiler.ByteCode;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal static class BuiltInFunctions
{
	public static readonly Dictionary<string, Opcode> BuiltInCalls = new(StringComparer.Ordinal)
	{
		["sin"]    = Opcode.Sin,
		["char"]   = Opcode.Char,
		["cos"]    = Opcode.Cos,
		["arctan"] = Opcode.Arctan,
		["vecx"]   = Opcode.Vecx,
		["vecy"]   = Opcode.Vecy,
		["abs"]    = Opcode.Abs,
		["int"]    = Opcode.Int,
		["exp"]    = Opcode.Exp,
		["log"]    = Opcode.Log,
		["random"] = Opcode.Random,
		["min"]    = Opcode.Min,
		["max"]    = Opcode.Max,
	};

	public static readonly Dictionary<string, Opcode> NonReversedBuiltInCalls = new(StringComparer.Ordinal) { ["pow"] = Opcode.Pow, ["getangle"] = Opcode.GetAngle, ["getdir"] = Opcode.GetDir };

	public static readonly HashSet<string> NonReturningBuiltInCalls = [with(StringComparer.Ordinal), "sleep", "setarray"];

	public static readonly HashSet<string> NonReturningMethodCalls =
	[
		with(StringComparer.Ordinal),
		"clear",
		"add",
		"delete",
		"insert",
		"remove",
		"replace",
	];
}