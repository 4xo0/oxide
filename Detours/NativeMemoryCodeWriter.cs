using System;
using Iced.Intel;

namespace Oxide.Detours;

internal sealed unsafe class NativeMemoryCodeWriter : CodeWriter
{
    private readonly byte* buffer;
    private readonly int capacity;

    public int Position { get; private set; }

    public NativeMemoryCodeWriter(byte* buffer, int capacity)
    {
        this.buffer = buffer;
        this.capacity = capacity;
    }

    public override void WriteByte(byte value)
    {
        if (Position >= capacity)
            throw new InvalidOperationException("Code writer buffer overflow.");

        buffer[Position++] = value;
    }
}
