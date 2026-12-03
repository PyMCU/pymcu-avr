using FluentAssertions;
using NUnit.Framework;
using Avr8Sharp.TestKit.Boards;
using Avr8Sharp.TestKit;

namespace PyMCU.IntegrationTests.Tests.AVR;

/// <summary>
/// One routine registered with compile_isr() at INT0 and at INT1. The vector table has a
/// slot per vector, so the compiler gives each its own entry that calls the shared body:
/// an edge on either pin must reach it.
/// </summary>
[TestFixture]
public class IsrOneHandlerTwoVectorsTests
{
    private SimSession _session = null!;

    [OneTimeSetUp]
    public void BuildFirmware() =>
        _session = new SimSession(PymcuCompiler.BuildFixture("isr-one-handler-two-vectors"));

    private ArduinoUnoSimulation Boot()
    {
        var uno = _session.Reset();
        uno.PortD.SetPinValue(2, true);
        uno.PortD.SetPinValue(3, true);
        uno.RunUntilSerial(uno.Serial, "TWO VECTORS\n");
        return uno;
    }

    [Test]
    public void Int0Edge_ReachesTheSharedHandler()
    {
        var uno = Boot();
        uno.PortD.SetPinValue(2, false);
        uno.RunUntilSerial(uno.Serial, s => s.Contains("1\n"), maxMs: 100);
        uno.Serial.Text.Should().Contain("1\n");
    }

    [Test]
    public void Int1Edge_ReachesTheSharedHandler()
    {
        var uno = Boot();
        uno.PortD.SetPinValue(3, false);
        uno.RunUntilSerial(uno.Serial, s => s.Contains("1\n"), maxMs: 100);
        uno.Serial.Text.Should().Contain("1\n");
    }

    [Test]
    public void BothEdges_AreCountedByTheSameRoutine()
    {
        var uno = Boot();
        uno.PortD.SetPinValue(2, false);
        uno.RunMilliseconds(5);
        uno.PortD.SetPinValue(3, false);
        uno.RunUntilSerial(uno.Serial, s => s.Contains("2\n"), maxMs: 100);
        uno.Serial.Text.Should().Contain("2\n");
    }
}
