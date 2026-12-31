using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Windows.Win32.Storage.FileSystem;

public partial struct FILE_ID_128 : IComparable<FILE_ID_128>, IEquatable<FILE_ID_128>
{
    public unsafe long LowPart
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get
        {
            ref var ptr = ref Unsafe.As<byte, long>(ref Unsafe.AsRef(in Identifier.Value[0]));
            return ptr;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private init
        {
            ref var ptr = ref Unsafe.As<byte, long>(ref Unsafe.AsRef(in Identifier.Value[0]));
            ptr = value;
        }
    }

    public unsafe long HighPart
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get
        {
            ref var ptr = ref Unsafe.As<byte, long>(ref Unsafe.AsRef(in Identifier.Value[8]));
            return ptr;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private init
        {
            ref var ptr = ref Unsafe.As<byte, long>(ref Unsafe.AsRef(in Identifier.Value[8]));
            ptr = value;
        }
    }
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FILE_ID_128(long lo, long hi)
    {
        LowPart = lo;
        HighPart = hi;
    }

    public readonly unsafe bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Unsafe.ReadUnaligned<UInt128>(in Identifier.Value[0]) == default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void WriteTo(Span<byte> dest)
    {
        Unsafe.WriteUnaligned(ref dest[0], this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int CompareTo(FILE_ID_128 other)
    {
        int c = HighPart.CompareTo(other.HighPart);
        return c != 0 ? c : LowPart.CompareTo(other.LowPart);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly override string ToString() => $"{HighPart:X16}{LowPart:X16}";

    /// <summary>Inverse of <see cref="ToString"/>.</summary>
    public static FILE_ID_128 Parse(string text)
        => new(
            long.Parse(text.AsSpan(16), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            long.Parse(text.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe bool operator ==(FILE_ID_128 left, FILE_ID_128 right)
    {
        return Unsafe.ReadUnaligned<UInt128>(in left.Identifier.Value[0]) == Unsafe.ReadUnaligned<UInt128>(in right.Identifier.Value[0]);
    }
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe bool operator !=(FILE_ID_128 left, FILE_ID_128 right)
    {
        return Unsafe.ReadUnaligned<UInt128>(in left.Identifier.Value[0]) != Unsafe.ReadUnaligned<UInt128>(in right.Identifier.Value[0]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(FILE_ID_128 other)
    {
        return this == other;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly override bool Equals([NotNullWhen(true)] object? obj)
    {
        return obj is FILE_ID_128 other && this == other;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly override unsafe int GetHashCode()
    {
        return Unsafe.ReadUnaligned<UInt128>(in Identifier.Value[0]).GetHashCode();
    }
}