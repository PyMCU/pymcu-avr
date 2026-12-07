using PyMCU.Backend.Targets.AVR;
using PyMCU.Common.Models;
using PyMCU.IR;
using Xunit;
using IrBinaryOp = PyMCU.IR.BinaryOp;

namespace PyMCU.UnitTests;

// A comparison runs at the width of the WIDER operand. The width used to come from the
// left operand alone, so a constant on the left (typed by its magnitude, 16 bits for
// 65534) narrowed `65534 == v` over an int32 `v` to the low two bytes: v = 131070 compared
// equal to 65534 because bytes 3 and 4 of v were never read.
//
// WHAT DISCRIMINATES: the fourth byte of the compare, `CPC R23, R21`, only exists when the
// compare is 32 bits wide. A 16-bit compare ends at `CPC R25, R19`.
public class AvrCompareWidthTests
{
    private static readonly DeviceConfig Atmega328p = new() { Chip = "atmega328p", Arch = "avr" };

    private static string Compile(Instruction compare)
    {
        var prog = new ProgramIR();
        prog.Functions.Add(new Function
        {
            Name = "main",
            Body = new List<Instruction> { compare, new Label("L_far"), new Return(new NoneVal()) },
        });
        prog.Device ??= ChipCatalog.For("atmega328p");
        var sw = new StringWriter();
        new AvrCodeGen(Atmega328p).Compile(prog, sw);
        return sw.ToString();
    }

    private static bool FourByteCompare(string asm) => asm.Contains("CPC\tR23, R21");

    private static Instruction Jump(string kind, Val a, Val b) => kind switch
    {
        "eq" => new JumpIfEqual(a, b, "L_far"),
        "ne" => new JumpIfNotEqual(a, b, "L_far"),
        "lt" => new JumpIfLessThan(a, b, "L_far"),
        "ge" => new JumpIfGreaterOrEqual(a, b, "L_far"),
        "le" => new JumpIfLessOrEqual(a, b, "L_far"),
        _ => new JumpIfGreaterThan(a, b, "L_far"),
    };

    [Theory]
    [InlineData("eq")] [InlineData("ne")] [InlineData("lt")]
    [InlineData("ge")] [InlineData("le")] [InlineData("gt")]
    public void JumpWithConstantOnTheLeft_ComparesAll32Bits(string kind)
    {
        foreach (var type in new[] { DataType.INT32, DataType.UINT32 })
        {
            var asm = Compile(Jump(kind, new Constant(65534), new Variable("v", type)));
            Assert.True(FourByteCompare(asm), $"{kind} {type}: bytes 3 and 4 of v must be compared:\n" + asm);
        }
    }

    [Theory]
    [InlineData("eq")] [InlineData("ne")] [InlineData("lt")]
    [InlineData("ge")] [InlineData("le")] [InlineData("gt")]
    public void JumpWithConstantOnTheRight_ComparesAll32Bits(string kind)
    {
        foreach (var type in new[] { DataType.INT32, DataType.UINT32 })
        {
            var asm = Compile(Jump(kind, new Variable("v", type), new Constant(65534)));
            Assert.True(FourByteCompare(asm), $"{kind} {type}: bytes 3 and 4 of v must be compared:\n" + asm);
        }
    }

    [Theory]
    [InlineData(IrBinaryOp.Equal)] [InlineData(IrBinaryOp.NotEqual)] [InlineData(IrBinaryOp.LessThan)]
    [InlineData(IrBinaryOp.GreaterEqual)] [InlineData(IrBinaryOp.LessEqual)] [InlineData(IrBinaryOp.GreaterThan)]
    public void ValueWithConstantOnTheLeft_ComparesAll32Bits(IrBinaryOp op)
    {
        foreach (var type in new[] { DataType.INT32, DataType.UINT32 })
        {
            var asm = Compile(new Binary(op, new Constant(65534), new Variable("v", type),
                new Variable("r", DataType.UINT8)));
            Assert.True(FourByteCompare(asm), $"{op} {type}: bytes 3 and 4 of v must be compared:\n" + asm);
        }
    }

    [Fact]
    public void ASixteenBitVariableAgainstA32BitConstant_ComparesAll32Bits()
    {
        // 70000 does not fit 16 bits: truncating the compare to the variable's width
        // would make `v == 70000` true for v = 4464.
        var onLeft = Compile(new JumpIfEqual(new Variable("v", DataType.UINT16), new Constant(70000), "L_far"));
        var onRight = Compile(new JumpIfEqual(new Constant(70000), new Variable("v", DataType.UINT16), "L_far"));

        Assert.True(FourByteCompare(onLeft), onLeft);
        Assert.True(FourByteCompare(onRight), onRight);
    }

    [Fact]
    public void TwoSixteenBitOperands_StayAtSixteenBits()
    {
        var asm = Compile(new JumpIfEqual(new Constant(65534), new Variable("v", DataType.UINT16), "L_far"));

        Assert.False(FourByteCompare(asm), "a 16-bit compare must not grow:\n" + asm);
    }
}
