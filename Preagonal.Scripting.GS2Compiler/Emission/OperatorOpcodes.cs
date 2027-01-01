using Preagonal.Scripting.GS2Compiler.ByteCode;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal static class OperatorOpcodes
{
	public static Opcode BinaryOpcode(string op) =>
		op switch
		{
			"+"          => Opcode.Add,
			"-"          => Opcode.Sub,
			"*"          => Opcode.Mul,
			"/"          => Opcode.Div,
			"%"          => Opcode.Mod,
			"^"          => Opcode.Pow,
			"@"          => Opcode.Join,
			"=="         => Opcode.Eq,
			"!="         => Opcode.Neq,
			"<"          => Opcode.Lt,
			"<=" or "=<" => Opcode.Lte,
			">"          => Opcode.Gt,
			">=" or "=>" => Opcode.Gte,
			"&"          => Opcode.BitAnd,
			"|"          => Opcode.BitOr,
			"xor"        => Opcode.BitXor,
			"<<"         => Opcode.ShiftLeft,
			">>"         => Opcode.ShiftRight,
			"&&"         => Opcode.And,
			"||"         => Opcode.Or,
			_            => Opcode.None,
		};

	public static Opcode CompoundOpcode(string op) =>
		op switch
		{
			"<<=" => Opcode.ShiftLeft,
			">>=" => Opcode.ShiftRight,
			"^="  => Opcode.Pow,
			_     => BinaryOpcode(op[0].ToString()),
		};
}