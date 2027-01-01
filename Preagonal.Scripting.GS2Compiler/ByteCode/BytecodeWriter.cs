using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Preagonal.Scripting.GS2Compiler.Enums;

namespace Preagonal.Scripting.GS2Compiler.ByteCode;

internal sealed class BytecodeWriter
{
	private readonly int                     _gs1EventFlags;
	private readonly ScriptGrammar           _grammar;
	private readonly List<byte>              _code           = [];
	private readonly List<string>            _strings        = [];
	private readonly Dictionary<string, int> _stringIndex    = new(StringComparer.Ordinal);
	private readonly List<FunctionEntry>     _functions      = [];
	private readonly HashSet<string>         _functionSet    = new(StringComparer.Ordinal);
	private readonly List<int>               _prejumpPatches = [];
	private          Opcode                  _lastOp         = Opcode.None;
	public           int                     OpIndex { get; private set; }

	public BytecodeWriter(int gs1EventFlags, ScriptGrammar grammar)
	{
		_gs1EventFlags = gs1EventFlags;
		_grammar       = grammar;
	}

	public int GetString(string value)
	{
		if (_stringIndex.TryGetValue(value, out var index)) return index;
		index = _strings.Count;
		_strings.Add(value);
		_stringIndex[value] = index;
		return index;
	}

	public bool AddFunction(string name, string hashName, bool qualified, int opIndex)
	{
		if (!qualified && !_functionSet.Add(name)) return false;
		_functions.Add(new(name, hashName, qualified, opIndex));
		return true;
	}

	public void AddPrejumpPatch(int pos) => _prejumpPatches.Add(pos);

	public void PatchPrejumps()
	{
		foreach (var loc in _prejumpPatches) PatchShort(loc, OpIndex);
		_prejumpPatches.Clear();
	}

	public void Emit(Opcode op)
	{
		_code.Add((byte)op);
		_lastOp = op;
		OpIndex++;
	}

	public void EmitNumberOperand(int value)
	{
		_code.Add(OperandPrefix.NumberShort);
		WriteShort(_code, value);
	}

	public int EmitNumberOperandPlaceholder()
	{
		_code.Add(OperandPrefix.NumberShort);
		var pos = _code.Count;
		WriteShort(_code, 0);
		return pos;
	}

	public void PatchShort(int pos, int value)
	{
		_code[pos]     = (byte)((value >> 8) & 0xFF);
		_code[pos + 1] = (byte)(value & 0xFF);
	}

	public void EmitDynamicStringIndex(int value)
	{
		if (value <= byte.MaxValue)
		{
			_code.Add(OperandPrefix.IndexByte);
			_code.Add((byte)value);
		}
		else if (value <= ushort.MaxValue)
		{
			_code.Add(OperandPrefix.IndexShort);
			WriteShort(_code, value);
		}
		else
		{
			_code.Add(OperandPrefix.IndexInt);
			WriteInt(_code, value);
		}
	}

	public void EmitDynamicNumber(int value)
	{
		var offset = _lastOp == Opcode.TypeNumber || _lastOp == Opcode.SetIndex || _lastOp == Opcode.SetIndexTrue ? 3 : 0;
		if (value >= sbyte.MinValue && value <= sbyte.MaxValue)
		{
			_code.Add((byte)(OperandPrefix.IndexByte + offset));
			_code.Add(unchecked((byte)(sbyte)value));
		}
		else if (value >= short.MinValue && value <= short.MaxValue)
		{
			_code.Add((byte)(OperandPrefix.IndexShort + offset));
			WriteShort(_code, value);
		}
		else
		{
			_code.Add((byte)(OperandPrefix.IndexInt + offset));
			WriteInt(_code, value);
		}
	}

	public void EmitDoubleNumber(string value)
	{
		_code.Add(OperandPrefix.Double);
		WriteCString(_code, value);
	}

	public byte[] ToArray()
	{
		PatchPrejumps();
		RedirectSetIndexTargets();
		MinimizeDynamicNumbers();
		List<byte> result        = [];
		List<byte> gs1EventFlags = [];
		WriteInt(gs1EventFlags, _gs1EventFlags);
		WriteSegment(result, BytecodeSegment.Gs1EventFlags, gs1EventFlags);
		List<byte> functions = [];
		foreach (var function in OrderedFunctions())
		{
			WriteInt(functions, function.OpIndex);
			WriteCString(functions, function.Name);
		}

		WriteSegment(result, BytecodeSegment.FunctionNames, functions);
		List<byte> strings = [];
		foreach (var str in _strings) WriteCString(strings, str);
		WriteSegment(result, BytecodeSegment.Strings, strings);
		WriteSegment(result, BytecodeSegment.Bytecode, _code);
		return [.. result];
	}

	private void RedirectSetIndexTargets()
	{
		if (_code.Count == 0) return;

		// Every instruction consumes at least one byte. Decode into one arena in opcode order.
		var arena = ArrayPool<Instruction>.Shared.Rent(_code.Count);
		try
		{
			var instructions = ReadInstructions(arena);
			// Work backwards so widening an operand cannot move a pending patch.
			for (var index = instructions.Length - 1; index >= 0; index--)
			{
				ref readonly var instruction = ref instructions[index];
				if (!(IsTargetInstruction(instruction.Op) || instruction.Op == Opcode.SetIndex) || instruction.OperandValue is not { } value) continue;
				var target = ResolveSetIndexTarget(value, instructions, _grammar == ScriptGrammar.GS1 ? instruction.Op : Opcode.None, index + 1);
				if (target != value) WriteDynamicNumber(instruction.OperandOffset, target);
			}
		}
		finally
		{
			ArrayPool<Instruction>.Shared.Return(arena);
		}
	}

	private static int ResolveSetIndexTarget(int target, Span<Instruction> instructions, Opcode sourceOp, int visitId)
	{
		while ((uint)target < (uint)instructions.Length)
		{
			ref var instruction = ref instructions[target];
			if (instruction.VisitedBy == visitId || instruction.OperandValue is not { } nextTarget) break;
			if (instruction.Op != Opcode.SetIndex && !(sourceOp == Opcode.Or && instruction.Op == Opcode.Or)) break;

			// Each source has a distinct nonzero ID, so cycles need no per-jump collection.
			instruction.VisitedBy = visitId;
			target                = nextTarget;
		}

		return target;
	}

	private Span<Instruction> ReadInstructions(Span<Instruction> arena)
	{
		var offset = 0;
		var count  = 0;
		while (offset < _code.Count)
		{
			var op            = (Opcode)_code[offset++];
			var operandOffset = offset;
			var (value, length) = HasDynamicOperand(op) && offset < _code.Count ? ReadDynamicOperand(offset) : (null, 0);
			offset         += length;
			arena[count++] =  new(op, operandOffset, value);
		}

		return arena[..count];
	}

	private (int? Value, int Length) ReadDynamicOperand(int offset) =>
		_code[offset] switch
		{
			OperandPrefix.IndexByte or OperandPrefix.NumberByte   => ((sbyte)_code[offset + 1], 2),
			OperandPrefix.IndexShort or OperandPrefix.NumberShort => ((short)((_code[offset + 1] << 8) | _code[offset + 2]), 3),
			OperandPrefix.IndexInt or OperandPrefix.NumberInt     => ((_code[offset + 1] << 24) | (_code[offset + 2] << 16) | (_code[offset + 3] << 8) | _code[offset + 4], 5),
			OperandPrefix.Double                                  => (null, DynamicStringLength(offset)),
			_                                                     => (null, 0),
		};

	private int DynamicStringLength(int offset)
	{
		var end = offset + 1;
		while (end < _code.Count && _code[end++] != 0)
		{
		}

		return end - offset;
	}

	private void WriteDynamicNumber(int offset, int value)
	{
		if (value < short.MinValue || value > short.MaxValue) throw new InvalidOperationException("bytecode jump target is out of range");
		if (_code[offset] == OperandPrefix.NumberByte)
		{
			_code[offset] = OperandPrefix.NumberShort;
			_code.Insert(offset + 1, 0);
		}
		else if (_code[offset] != OperandPrefix.NumberShort) _code[offset] = OperandPrefix.NumberShort;

		PatchShort(offset + 1, value);
	}

	private static bool HasDynamicOperand(Opcode op) => op is Opcode.SetIndex or Opcode.SetIndexTrue or Opcode.Or or Opcode.If or Opcode.And or Opcode.TypeNumber or Opcode.TypeString or Opcode.TypeVar or Opcode.StoreRegister or Opcode.LoadRegister or Opcode.InRange or Opcode.With or Opcode.Foreach;

	private static bool IsTargetInstruction(Opcode op) => op is Opcode.SetIndexTrue or Opcode.Or or Opcode.If or Opcode.And;

	private void MinimizeDynamicNumbers()
	{
		var i = 0;
		while (i < _code.Count)
		{
			switch (_code[i])
			{
				case OperandPrefix.IndexByte or OperandPrefix.NumberByte:
					i += 2;
					break;
				case OperandPrefix.IndexShort:
					i += 3;
					break;
				case OperandPrefix.NumberShort:
				{
					var value = (short)((_code[i + 1] << 8) | _code[i + 2]);
					if (value >= sbyte.MinValue && value <= sbyte.MaxValue)
					{
						_code[i]     = OperandPrefix.NumberByte;
						_code[i + 1] = unchecked((byte)(sbyte)value);
						_code.RemoveAt(i + 2);
						i += 2;
					}
					else i += 3;

					break;
				}
				case OperandPrefix.IndexInt or OperandPrefix.NumberInt:
					i += 5;
					break;
				case OperandPrefix.Double:
					i++;
					while (i < _code.Count && _code[i++] != 0)
					{
					}

					break;
				default:
					i++;
					break;
			}
		}
	}

	private IEnumerable<FunctionEntry> OrderedFunctions()
	{
		foreach (var entry in NativeHash.Order(_functions.Where(function => !function.Qualified), function => function.HashName)) yield return entry;
		foreach (var entry in _functions.Where(function => function.Qualified)) yield return entry;
	}

	private static void WriteSegment(List<byte> target, BytecodeSegment type, List<byte> bytes)
	{
		WriteInt(target, (int)type);
		WriteInt(target, bytes.Count);
		target.AddRange(bytes);
	}

	private static void WriteCString(List<byte> target, string value)
	{
		target.AddRange(Encoding.UTF8.GetBytes(value));
		target.Add(0);
	}

	private static void WriteShort(List<byte> target, int value)
	{
		target.Add((byte)((value >> 8) & 0xFF));
		target.Add((byte)(value & 0xFF));
	}

	private static void WriteInt(List<byte> target, int value)
	{
		target.Add((byte)((value >> 24) & 0xFF));
		target.Add((byte)((value >> 16) & 0xFF));
		target.Add((byte)((value >> 8) & 0xFF));
		target.Add((byte)(value & 0xFF));
	}
}