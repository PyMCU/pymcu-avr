using System.Text.RegularExpressions;
using PyMCU.Backend.Targets.AVR;
using PyMCU.Common.Models;
using PyMCU.IR;
using Xunit;
using IrBinaryOp = PyMCU.IR.BinaryOp;

namespace PyMCU.UnitTests;

public class AvrDeviceLayoutTests
{
    private static string Compile(string chip, params Instruction[] body)
    {
        var prog = new ProgramIR().WithGeometry(chip);
        prog.Functions.Add(new Function { Name = "main", Body = body.ToList() });
        var codegen = new AvrCodeGen(new DeviceConfig { TargetChip = chip, Arch = "avr" });
        var sw = new StringWriter();
        codegen.Compile(prog, sw);
        return sw.ToString();
    }

    private static string Blink(string chip)
        => Compile(chip, new Copy(new Constant(1), new MemoryAddress(0x25)));

    public static IEnumerable<object[]> AvrChips()
        => ChipCatalog.AvrChips().Select(c => new object[] { c.Chip, c.RamStart, c.RamSize });

    [Theory]
    [MemberData(nameof(AvrChips))]
    public void SramLayout_MatchesTheChipCatalog(string chip, int ramStart, int ramSize)
    {
        var asm = Blink(chip);

        Assert.Contains($".equ RAMSTART, 0x{ramStart:X4}", asm);
        Assert.Contains($".equ RAMEND, 0x{ramStart + ramSize - 1:X4}", asm);
    }

    // _VECTORS_SIZE / 4 in iom328p.h, iom32u4.h and iom2560.h. The table was 26 slots for
    // every chip: on an ATmega32U4 the handlers for ADC, TWI, Timer3 and Timer4 had no slot,
    // and program code sat where vectors 26..42 belong.
    [Theory]
    [InlineData("atmega328p", 26)]
    [InlineData("atmega32u4", 43)]
    [InlineData("atmega2560", 57)]
    public void VectorTable_HasOneSlotPerVectorOfTheChip(string chip, int vectors)
    {
        var asm = Blink(chip).Replace("\r\n", "\n");

        Assert.Equal(vectors - 1, Regex.Matches(asm, @"\tRJMP\t__bad_interrupt\n").Count);
        Assert.Contains($".org 0x{(vectors - 1) * 2:X4}\n\tRJMP\t__bad_interrupt", asm);
        Assert.DoesNotContain($".org 0x{vectors * 2:X4}\n\tRJMP", asm);
    }

    private static string WithIsr(string chip, int vector)
    {
        var prog = new ProgramIR().WithGeometry(chip);
        prog.Functions.Add(new Function { Name = "main", Body = [] });
        prog.Functions.Add(new Function
        {
            Name = "isr", Body = [], IsInterrupt = true, InterruptVector = vector,
        });
        var sw = new StringWriter();
        new AvrCodeGen(new DeviceConfig { TargetChip = chip, Arch = "avr" }).Compile(prog, sw);
        return sw.ToString().Replace("\r\n", "\n");
    }

    [Fact]
    public void AnAtmega32u4Handler_PastTheAtmega328pTable_GetsItsSlot()
    {
        // ADC is vector 29 on the ATmega32U4: byte address 0x3A, past the old 0x32 limit.
        Assert.Contains(".org 0x003A\n\tRJMP\tisr", WithIsr("atmega32u4", 0x3A));
    }

    [Fact]
    public void AVectorTheChipDoesNotHave_IsRefused_NamingTheChipsRange()
    {
        var ex = Assert.ThrowsAny<Exception>(() => WithIsr("atmega328p", 0x3A));
        Assert.Contains("0x02..0x32 for atmega328p", ex.Message);
    }

    [Theory]
    [InlineData("atmega48")]
    [InlineData("atmega48p")]
    [InlineData("atmega88")]
    [InlineData("atmega88p")]
    [InlineData("attiny85")]
    [InlineData("attiny13")]
    public void VectorSlots_AreOneWord_WithoutJmpCall(string chip)
    {
        var asm = Blink(chip);

        Assert.Contains(".org 0x0001\n\tRJMP", asm.Replace("\r\n", "\n"));
        Assert.DoesNotContain("\tJMP\t", asm);
    }

    [Theory]
    [InlineData("atmega168")]
    [InlineData("atmega328p")]
    [InlineData("atmega2560")]
    [InlineData("atmega32u4")]
    public void VectorSlots_AreTwoWords_WithJmpCall(string chip)
    {
        var asm = Blink(chip);

        Assert.Contains(".org 0x0002\n\tRJMP", asm.Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("atmega48")]
    [InlineData("atmega88p")]
    [InlineData("attiny85")]
    public void Calls_AreRelative_WithoutJmpCall(string chip)
    {
        var asm = Compile(chip,
            new Binary(IrBinaryOp.Div,
                new Variable("a", DataType.UINT16),
                new Variable("b", DataType.UINT16),
                new Variable("c", DataType.UINT16)));

        Assert.Contains("\tRCALL\t__div16", asm);
        Assert.DoesNotContain("\tCALL\t", asm);
    }

    [Fact]
    public void Calls_StayAbsolute_WithJmpCall()
    {
        var asm = Compile("atmega328p",
            new Binary(IrBinaryOp.Div,
                new Variable("a", DataType.UINT16),
                new Variable("b", DataType.UINT16),
                new Variable("c", DataType.UINT16)));

        Assert.Contains("\tCALL\t__div16", asm);
    }

    [Fact]
    public void UnknownChip_IsRejected_InsteadOfGuessed()
    {
        // Geometry supplied, so what is under test is the backend catalog's refusal to
        // guess a RAMSTART, not the absence of a chip file.
        var prog = new ProgramIR
        {
            Device = new DeviceGeometry
            {
                Chip = "atmega1284p", RamSize = 16384, FlashSize = 131072,
            },
        };
        prog.Functions.Add(new Function
        {
            Name = "main",
            Body = [new Copy(new Constant(1), new MemoryAddress(0x25))],
        });

        var ex = Assert.Throws<Exception>(
            () => new AvrCodeGen(new DeviceConfig { TargetChip = "atmega1284p", Arch = "avr" })
                .Compile(prog, new StringWriter()));

        Assert.Contains("atmega1284p", ex.Message);
    }
}
