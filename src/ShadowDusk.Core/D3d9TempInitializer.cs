#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using ShadowDusk.Core.Reflection;

namespace ShadowDusk.Core;

/// <summary>
/// Post-pass over vkd3d's D3D9 SM2/SM3 token streams that zeroes every temporary register
/// component the shader can read before writing it. MojoShader refuses to load a shader that
/// reads a register nothing wrote ("Temp register r1 used uninitialized"), and the HLSL it
/// emits for FNA's D3D11 driver can fail with X4000 when only some components or some paths
/// were written.
///
/// <para>The HLSL is usually fine. vkd3d turns <c>if (c) n = a;</c> into
/// <c>n = c ? a : n</c>, which reads the old <c>n</c> even when this is its first
/// assignment, so an early <c>return</c> ahead of a real branch is enough to trigger it. A
/// matrix passed between the stages triggers it as well. The value read is never used, so
/// zero is as good as any.</para>
///
/// <para>Each register that needs it gets one <c>mov</c> ahead of the first instruction, with
/// only the components that need it in the writemask. The zero comes from a <c>def</c> the
/// shader already has, else from one added on a constant register nothing uses. A shader with
/// no such read is returned unchanged.</para>
/// </summary>
internal static class D3d9TempInitializer
{
    private const uint EndToken = 0x0000FFFF;
    private const uint CommentOpcode = 0x0000FFFE;
    private const uint PredicatedBit = 0x1000_0000;

    // What the register number field can hold.
    private const int MaxRegisters = 0x800;

    private const int RegTemp = 0;
    private const int RegConst = 2;

    /// <summary>Zeroes the temporary components <paramref name="bytecode"/> can read unwritten.</summary>
    public static Result<byte[], ShaderError> Initialize(byte[] bytecode, string sourceFile)
    {
        if (bytecode.Length < 8 || bytecode.Length % 4 != 0)
            return Result<byte[], ShaderError>.Ok(bytecode); // CtabReader reports it

        uint version = ReadU32(bytecode, 0);
        bool sm3 = ((version >> 8) & 0xFF) >= 3;
        int constantLimit = (version >> 16) == 0xFFFE ? 256 : sm3 ? 224 : 32;

        var written = new byte[MaxRegisters];
        var unwrittenReads = new byte[MaxRegisters];
        var usedConstants = new bool[constantLimit];
        uint? zeroSource = null;
        int firstInstruction = -1;

        // One entry per open if/rep/loop: the components written before it, and after its
        // if arm once an else is reached.
        var blocks = new Stack<(byte[] Before, byte[]? IfArm)>();

        int pos = 4;
        while (pos + 4 <= bytecode.Length)
        {
            uint token = ReadU32(bytecode, pos);
            if (token == EndToken)
                break;

            if ((token & 0xFFFF) == CommentOpcode)
            {
                pos += 4 + (int)((token >> 16) & 0x7FFF) * 4;
                continue;
            }

            var opcode = (Op)(token & 0xFFFF);
            int operands = pos + 4;
            int operandCount = (int)((token >> 24) & 0xF);
            int next = operands + operandCount * 4;
            if (next > bytecode.Length)
                return Fail(sourceFile, "token stream truncated or desynchronized");

            switch (opcode)
            {
                case Op.Def:
                    uint constant = ReadU32(bytecode, operands) & 0x7FF;
                    MarkUsed(usedConstants, (int)constant, 1);
                    for (uint c = 0; c < 4 && zeroSource is null; c++)
                    {
                        if (ReadU32(bytecode, operands + 4 + (int)c * 4) == 0)
                            zeroSource = ConstantSource(constant, component: c);
                    }
                    pos = next;
                    continue;
                case Op.Dcl or Op.DefI or Op.DefB:
                    pos = next;
                    continue;
            }

            if (firstInstruction < 0)
                firstInstruction = pos;

            bool hasDestination = HasDestination(opcode);
            uint destination = hasDestination ? ReadU32(bytecode, operands) : 0;
            byte writemask = (byte)((destination >> 16) & 0xF);

            for (int o = hasDestination ? operands + 4 : operands; o < next; o += 4)
            {
                uint source = ReadU32(bytecode, o);
                int register = (int)(source & 0x7FF);
                if (RegisterType(source) == RegConst)
                    MarkUsed(usedConstants, register, 1);
                if (RegisterType(source) != RegTemp)
                    continue;

                byte read = opcode == Op.TexKill
                    ? (byte)((source >> 16) & 0xF) // written like a destination, but read
                    : ComponentsRead(source, IsComponentwise(opcode) ? writemask : (byte)0xF);
                unwrittenReads[register] |= (byte)(read & ~written[register]);
            }

            // A predicated write may not happen, so it does not count as one.
            if (hasDestination && RegisterType(destination) == RegTemp && (token & PredicatedBit) == 0)
                written[destination & 0x7FF] |= writemask;

            switch (opcode)
            {
                case Op.If or Op.Ifc or Op.Rep or Op.Loop:
                    blocks.Push(((byte[])written.Clone(), null));
                    break;
                case Op.Else or Op.EndIf or Op.EndRep or Op.EndLoop when blocks.Count == 0:
                    return Fail(sourceFile, "unbalanced flow control");
                case Op.Else:
                    byte[] before = blocks.Pop().Before;
                    blocks.Push((before, written));
                    written = (byte[])before.Clone();
                    break;
                case Op.EndIf or Op.EndRep or Op.EndLoop:
                    // Written after the block means written on both ways through it. Without
                    // an else, or for a loop that runs zero times, one way skips the body.
                    var (beforeBlock, ifArm) = blocks.Pop();
                    byte[] otherWay = ifArm ?? beforeBlock;
                    for (int r = 0; r < written.Length; r++)
                        written[r] &= otherWay[r];
                    break;
            }

            pos = next;
        }

        if (Array.TrueForAll(unwrittenReads, mask => mask == 0))
            return Result<byte[], ShaderError>.Ok(bytecode);

        var inserted = new List<uint>();
        if (zeroSource is null)
        {
            // The constant table counts too: an array read through a0 shows only its base
            // register in the instructions.
            var ctab = CtabReader.Read(bytecode, sourceFile);
            if (ctab.IsFailure)
                return Result<byte[], ShaderError>.Fail(ctab.Error);
            foreach (CtabConstant c in ctab.Value.Constants)
            {
                if (c.RegisterSet == CtabRegisterSet.Float4)
                    MarkUsed(usedConstants, c.RegisterIndex, c.RegisterCount);
            }

            int free = Array.IndexOf(usedConstants, false);
            if (free < 0)
                return Fail(sourceFile, $"all {constantLimit} constant registers are in use, so none is left to hold the zero that initializes temporary registers");

            inserted.AddRange([0x0500_0000u | (uint)Op.Def, 0xA00F_0000u | (uint)free, 0, 0, 0, 0]);
            zeroSource = ConstantSource((uint)free, component: 0);
        }

        for (uint r = 0; r < unwrittenReads.Length; r++)
        {
            if (unwrittenReads[r] != 0)
                inserted.AddRange([0x0200_0000u | (uint)Op.Mov, 0x8000_0000u | ((uint)unwrittenReads[r] << 16) | r, zeroSource.Value]);
        }

        var output = new byte[bytecode.Length + inserted.Count * 4];
        bytecode.AsSpan(0, firstInstruction).CopyTo(output);
        for (int i = 0; i < inserted.Count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(firstInstruction + i * 4), inserted[i]);
        bytecode.AsSpan(firstInstruction).CopyTo(output.AsSpan(firstInstruction + inserted.Count * 4));
        return Result<byte[], ShaderError>.Ok(output);
    }

    private enum Op : uint
    {
        Mov = 0x01, Add = 0x02, Sub = 0x03, Mad = 0x04, Mul = 0x05, Min = 0x0A, Max = 0x0B,
        Slt = 0x0C, Sge = 0x0D, Lrp = 0x12, Frc = 0x13, Loop = 0x1B, Ret = 0x1C, EndLoop = 0x1D,
        Dcl = 0x1F, Abs = 0x23, Rep = 0x26, EndRep = 0x27, If = 0x28, Ifc = 0x29, Else = 0x2A,
        EndIf = 0x2B, Break = 0x2C, BreakC = 0x2D, DefB = 0x2F, DefI = 0x30, TexKill = 0x41,
        Def = 0x51, Cmp = 0x58, Dsx = 0x5B, Dsy = 0x5C, BreakP = 0x60,
    }

    private static bool HasDestination(Op opcode) => opcode is not
        (Op.If or Op.Ifc or Op.Else or Op.EndIf or Op.Rep or Op.EndRep or Op.Loop or Op.EndLoop
        or Op.Break or Op.BreakC or Op.BreakP or Op.Ret or Op.TexKill);

    /// <summary>
    /// Whether each written component reads only its own swizzle position. vkd3d fills the
    /// positions the writemask leaves out with whatever is handy, so those must not count as
    /// reads. Every other instruction is taken to read its whole swizzle: vkd3d fills the
    /// unused positions of those by repeating a used one.
    /// </summary>
    private static bool IsComponentwise(Op opcode) => opcode is
        Op.Mov or Op.Add or Op.Sub or Op.Mad or Op.Mul or Op.Min or Op.Max or Op.Slt or Op.Sge
        or Op.Lrp or Op.Frc or Op.Abs or Op.Cmp or Op.Dsx or Op.Dsy;

    private static byte ComponentsRead(uint source, byte positions)
    {
        int read = 0;
        for (int i = 0; i < 4; i++)
        {
            if ((positions & (1 << i)) != 0)
                read |= 1 << (int)((source >> (16 + i * 2)) & 0x3);
        }
        return (byte)read;
    }

    private static void MarkUsed(bool[] used, int index, int count)
    {
        for (int i = index; i < index + count && i < used.Length; i++)
            used[i] = true;
    }

    /// <summary>A source token reading one component of <c>c#</c> into all four positions.</summary>
    private static uint ConstantSource(uint register, uint component) =>
        0xA000_0000u | ((component * 0x55) << 16) | register;

    private static int RegisterType(uint token) =>
        (int)(((token >> 28) & 0x7) | (((token >> 11) & 0x3) << 3));

    private static uint ReadU32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));

    private static Result<byte[], ShaderError> Fail(string sourceFile, string detail) =>
        Result<byte[], ShaderError>.Fail(new ShaderError(
            File: sourceFile,
            Line: 0,
            Column: 0,
            Code: "SD0305",
            Message: "MojoShader-compatibility patch failed: " + detail));
}
