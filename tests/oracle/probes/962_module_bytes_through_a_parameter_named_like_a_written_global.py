# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A module-level bytes constant handed to a function whose parameter is called `buf`, read there with
# a run-time index, in a program that ALSO writes a bytearray called `buf`. The write is to another
# object, but the flash table for the constant was refused because the parameter's NAME had a store
# somewhere ("'_MATCH_ROM' is not addressable at run time"). adafruit_onewire hit it with the user's
# own `buf = bytearray(9)`.
_MATCH_ROM = b"\x55"
_PAIR = b"\x01\x02"


class Bus:
    def __init__(self) -> None:
        self.total = 0

    def write(self, buf, start=0, end=None):
        if end is None:
            end = len(buf)
        for i in range(start, end):
            self.total = self.total + buf[i]

    def readinto(self, buf):
        for i in range(len(buf)):
            buf[i] = i + 1


bus = Bus()
buf = bytearray(4)
bus.readinto(buf)
print(buf[3])
bus.write(_MATCH_ROM)
print(bus.total)
bus.write(_PAIR)
print(bus.total)
bus.write(b"\x10\x20")
print(bus.total)
print("END")
