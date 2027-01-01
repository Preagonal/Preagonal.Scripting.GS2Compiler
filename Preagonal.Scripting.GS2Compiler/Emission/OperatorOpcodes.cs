using Preagonal.Scripting.GS2Compiler.ByteCode;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal static class OperatorOpcodes
{
	public static Op BinaryOpcode(string op) =>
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

	public static Op CompoundOpcode(string op) =>
		op switch
		{
			"<<=" => Op.ShiftLeft,
			">>=" => Op.ShiftRight,
			"^="  => Op.Pow,
			_     => BinaryOpcode(op[0].ToString()),
		};
}