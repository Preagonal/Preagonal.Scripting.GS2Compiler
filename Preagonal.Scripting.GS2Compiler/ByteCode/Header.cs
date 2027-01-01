using System.Collections.Generic;
using System.Text;

namespace Preagonal.Scripting.GS2Compiler.ByteCode;

internal static class Header
{
	public static byte[] Wrap(byte[] bytecode, string type, string name)
	{
		var info = Encoding.UTF8.GetBytes($"{type},{name},0,");
		List<byte> result =
		[
			0xAC, (byte)((info.Length >> 8) & 0xFF), (byte)(info.Length & 0xFF),
			.. info,

			.. bytecode,
		];
		return [.. result];
	}
}