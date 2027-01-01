using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Preagonal.Scripting.GS2Compiler.ByteCode;

internal static class NativeHash
{
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public static T[] Order<T>(IEnumerable<T> values, Func<T, string> name)
	{
		// Native THashList starts at 32 buckets, grows eightfold, and prepends collisions.
		var buckets = Enumerable.Range(0, 32).Select(_ => new List<T>()).ToArray();
		var count   = 0;
		foreach (var value in values)
		{
			if (count == buckets.Length)
			{
				var previous = buckets;
				buckets = [.. Enumerable.Range(0, previous.Length * 8).Select(_ => new List<T>())];
				foreach (var entry in previous.SelectMany(bucket => bucket))
					buckets[GraalNameHash(name(entry)) & (uint)(buckets.Length - 1)].Insert(0, entry);
			}

			buckets[GraalNameHash(name(value)) & (uint)(buckets.Length - 1)].Insert(0, value);
			count++;
		}

		return [.. buckets.SelectMany(bucket => bucket)];
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private static uint GraalNameHash(string name)
	{
		var hash = 0x1505u;
		foreach (var value in Encoding.UTF8.GetBytes(name))
		{
			var character = value is >= (byte)'A' and <= (byte)'Z' ? value + 32 : (sbyte)value;
			hash = unchecked(hash * 17 ^ (uint)character);
		}

		return hash;
	}
}