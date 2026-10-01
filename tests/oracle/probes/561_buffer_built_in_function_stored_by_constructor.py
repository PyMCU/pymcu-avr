# expect: match
# doc: docs/rfcs/0015-buffers-carry-their-length.md
# RFC 0015 layer D: a bytearray built INSIDE a function, returned, and only then handed to
# a constructor that stores it as a pure field alias (`self._rom = rom`); a @property getter
# hands it back, and a real subroutine measures it with len(). Used to link-fail with
# "undefined reference" (the field's own flattened name had no real storage allocated for
# it -- BindArrayAlias copied the size fact but not the address-ness).
from pymcu.types import uint8
from pymcu.chips.atmega328p import GPIOR0


def make_rom() -> bytearray:
    rom = bytearray(8)
    rom[0] = 40
    return rom


def consume(buf: bytearray) -> uint8:
    total: uint8 = 0
    for i in range(len(buf)):
        total += buf[i]
    return total


class Holder:
    def __init__(self, rom: bytearray) -> None:
        self._rom = rom

    @property
    def rom(self) -> bytearray:
        return self._rom


seed: uint8 = GPIOR0.value
h = Holder(make_rom())
print(len(h.rom), consume(h.rom), h.rom[0])
print("END")
