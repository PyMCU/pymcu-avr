# One handler on two vectors: INT0 (PD2) and INT1 (PD3), falling edge, both counted by the
# same routine. The table has one entry per vector, so each gets an entry of its own that
# calls the shared body; before that, the second compile_isr() was a build error.
from pymcu.types import uint8, compile_isr, asm
from pymcu.chips.atmega328p import EICRA, EIMSK
from pymcu.hal.uart import UART

edges: uint8 = 0


def on_edge():
    global edges
    edges = edges + 1


def main():
    compile_isr(on_edge, 0x0002)
    compile_isr(on_edge, 0x0004)
    EICRA.value = 0x0A
    EIMSK.value = 0x03
    uart = UART(9600)
    uart.println("TWO VECTORS")
    asm("SEI")
    seen: uint8 = 0
    while True:
        n: uint8 = edges
        if n != seen:
            seen = n
            uart.write(48 + n)
            uart.write('\n')
