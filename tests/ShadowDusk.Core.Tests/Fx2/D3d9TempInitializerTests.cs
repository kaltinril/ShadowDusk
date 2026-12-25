#nullable enable

using System.Buffers.Binary;
using ShadowDusk.Core;
using Shouldly;
using Xunit;

namespace ShadowDusk.Core.Tests.Fx2;

/// <summary>
/// Unit tests for <see cref="D3d9TempInitializer"/>, the pass that zeroes the temporary
/// register components a D3D9 shader can read before writing them. Token encodings as in
/// <see cref="D3d9BytecodePatcherTests"/>.
/// </summary>
public sealed class D3d9TempInitializerTests
{
    private const uint PsV3 = 0xFFFF0300;
    private const uint VsV3 = 0xFFFE0300;
    private const uint End = 0x0000FFFF;

    private const uint Mov = 0x02000001;
    private const uint Add = 0x03000002;
    private const uint Dp3 = 0x03000008;
    private const uint Def = 0x05000051;
    private const uint TexKill = 0x01000041;
    private const uint Ifc = 0x02050029;
    private const uint Else = 0x0000002A;
    private const uint EndIf = 0x0000002B;
    private const uint Rep = 0x01000026;
    private const uint EndRep = 0x00000027;
    private const uint Predicated = 0x1100_0000; // predicated bit plus one more operand

    private const uint X = 1, Y = 2, Xy = 3, Zw = 12, Xyzw = 15;
    private const uint Identity = 0xE4;
    private const uint AllX = 0x00, AllY = 0x55;
    private const uint One = 0x3F800000;

    private const uint ColorOut = 0x800F0800;  // oC0.xyzw
    private const uint InputXyzw = 0x90E40000; // v0.xyzw
    private const uint Predicate = 0xB0E41000; // p0
    private const uint Int0 = 0xF0E40000;      // i0

    private static uint Dest(uint register, uint mask) => 0x8000_0000 | (mask << 16) | register;
    private static uint Temp(uint register, uint swizzle = Identity) => 0x8000_0000 | (swizzle << 16) | register;
    private static uint Const(uint register, uint swizzle = Identity) => 0xA000_0000 | (swizzle << 16) | register;

    /// <summary><c>def c8, 1, 0, 1, 1</c>: the shader's own zero is c8.y.</summary>
    private static readonly uint[] OwnZero = [Def, 0xA00F0008, One, 0, One, One];

    private static uint[] Run(uint version, params uint[] body)
    {
        var result = D3d9TempInitializer.Initialize(Bytes([version, .. body, End]), "t.fx");
        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.Message : null);
        return Tokens(result.Value)[1..^1];
    }

    private static byte[] Bytes(uint[] tokens)
    {
        var bytes = new byte[tokens.Length * 4];
        for (int i = 0; i < tokens.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), tokens[i]);
        return bytes;
    }

    private static uint[] Tokens(byte[] bytes)
    {
        var tokens = new uint[bytes.Length / 4];
        for (int i = 0; i < tokens.Length; i++)
            tokens[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4));
        return tokens;
    }

    /// <summary>Asserts that only <c>mov r1.mask, c8.yyyy</c> was added, after the def.</summary>
    private static void ShouldZeroR1(uint mask, params uint[] body) =>
        Run(PsV3, [.. OwnZero, .. body]).ShouldBe([.. OwnZero, Mov, Dest(1, mask), Const(8, AllY), .. body]);

    private static void ShouldNotChange(params uint[] body) =>
        Run(PsV3, [.. OwnZero, .. body]).ShouldBe([.. OwnZero, .. body]);

    [Fact]
    public void RegisterNeverWritten_IsZeroedFromTheShadersOwnConstant() =>
        ShouldZeroR1(Xyzw, Mov, ColorOut, Temp(1));

    [Fact]
    public void OnlyTheUnwrittenComponentsAreZeroed() =>
        ShouldZeroR1(Zw, Mov, Dest(1, Xy), InputXyzw, Mov, ColorOut, Temp(1));

    [Fact]
    public void RegisterReadByTheInstructionThatFirstWritesIt_IsZeroed() =>
        ShouldZeroR1(X, Add, Dest(1, X), Temp(1, AllX), InputXyzw);

    [Fact]
    public void WrittenOnOneArmOnly_IsZeroed()
    {
        ShouldZeroR1(Xyzw, Ifc, Const(0), Const(1), Mov, Dest(1, Xyzw), InputXyzw, EndIf, Mov, ColorOut, Temp(1));
        ShouldZeroR1(Xyzw, Ifc, Const(0), Const(1), Else, Mov, Dest(1, Xyzw), InputXyzw, EndIf, Mov, ColorOut, Temp(1));
    }

    [Fact]
    public void WrittenOnTheOtherArm_DoesNotCountInsideTheElse() =>
        ShouldZeroR1(Xyzw, Ifc, Const(0), Const(1), Mov, Dest(1, Xyzw), InputXyzw, Else, Mov, ColorOut, Temp(1), EndIf);

    [Fact]
    public void WrittenOnBothArms_IsUnchanged() =>
        ShouldNotChange(Ifc, Const(0), Const(1), Mov, Dest(1, Xyzw), InputXyzw, Else, Mov, Dest(1, Xyzw), Const(2), EndIf, Mov, ColorOut, Temp(1));

    [Fact]
    public void WrittenOnlyInsideALoop_IsZeroed() =>
        ShouldZeroR1(Xyzw, Rep, Int0, Mov, Dest(1, Xyzw), InputXyzw, EndRep, Mov, ColorOut, Temp(1));

    [Fact]
    public void WrittenOnlyUnderAPredicate_IsZeroed() =>
        ShouldZeroR1(Xyzw, Mov | Predicated, Dest(1, Xyzw), InputXyzw, Predicate, Mov, ColorOut, Temp(1));

    [Fact]
    public void SwizzlePositionsOutsideTheWritemask_AreNotReads() =>
        // vkd3d writes `cmp r0.yz, ..., r1.xxyx`-style padding: only position x is read here.
        ShouldNotChange(Mov, Dest(1, X), InputXyzw, Mov, Dest(2, X), Temp(1));

    [Fact]
    public void DotProductsReadTheirWholeSwizzle_WhateverTheWritemask() =>
        ShouldZeroR1(Y | Zw, Mov, Dest(1, X), InputXyzw, Dp3, Dest(2, X), Temp(1), InputXyzw);

    [Fact]
    public void TexKillReadsItsOperand() =>
        ShouldZeroR1(Xyzw, TexKill, Dest(1, Xyzw));

    [Fact]
    public void VertexShader_IsZeroedToo() =>
        Run(VsV3, [.. OwnZero, Mov, 0xC00F0000, Temp(1)])
            .ShouldBe([.. OwnZero, Mov, Dest(1, Xyzw), Const(8, AllY), Mov, 0xC00F0000, Temp(1)]);

    // -------------------------------------------------------------------------
    // No zero in the shader's own constants: one is added on a free register
    // -------------------------------------------------------------------------

    /// <summary>A ps_3_0 stream whose constant table holds the given float registers, reading r1 unwritten.</summary>
    private static byte[] WithTable(params SyntheticCtabConstant[] constants)
    {
        byte[] table = Fx2SyntheticShaders.Build(PsV3, constants);
        int instructions = 8 + (int)(BitConverter.ToUInt32(table, 4) >> 16) * 4;
        return [.. table[..instructions], .. Bytes([Mov, ColorOut, Temp(1), End])];
    }

    private static SyntheticCtabConstant Floats(string name, ushort register, ushort count) =>
        new(name, RegisterSet: 2, RegisterIndex: register, RegisterCount: count,
            Class: 1, Type: 3, Rows: 1, Columns: 4, Elements: count);

    [Theory]
    [InlineData(0, 3, 3)]     // the first register after the table's
    [InlineData(1, 223, 0)]   // c1 to c223 taken, the last one included
    public void NoZeroConstant_AddsOneOnARegisterTheTableLeavesFree(int first, int count, int expected)
    {
        byte[] input = WithTable(Floats("A", (ushort)first, (ushort)count));

        var result = D3d9TempInitializer.Initialize(input, "t.fx");

        result.IsSuccess.ShouldBeTrue();
        Tokens(result.Value)[^13..].ShouldBe([
            Def, 0xA00F0000 | (uint)expected, 0, 0, 0, 0,
            Mov, Dest(1, Xyzw), Const((uint)expected, AllX),
            Mov, ColorOut, Temp(1), End]);
    }

    [Fact]
    public void NoZeroConstantAndNoFreeRegister_FailsSD0305()
    {
        var result = D3d9TempInitializer.Initialize(WithTable(Floats("A", 0, 224)), "t.fx");

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("SD0305");
        result.Error.Message.ShouldContain("224 constant registers", Case.Sensitive);
    }
}
