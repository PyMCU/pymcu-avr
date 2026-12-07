# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A comparison runs at the width of the wider operand. With the constant on the LEFT and a
# 32-bit parameter on the right the compare used to run at the constant's own width (two
# bytes for 65534), so 131070 answered as 65534. The values share their low 16 bits.
from pymcu.types import int32, uint32
from pymcu.chips.atmega328p import GPIOR0

def s(v: int32) -> int:
    r = 0
    if 65534 == v:
        r = r + 1
    if 65534 != v:
        r = r + 2
    if 65534 < v:
        r = r + 4
    if 65534 > v:
        r = r + 8
    if 65534 <= v:
        r = r + 16
    if 65534 >= v:
        r = r + 32
    return r

def u(v: uint32) -> int:
    r = 0
    if 65534 == v:
        r = r + 1
    if 65534 < v:
        r = r + 4
    if 65534 > v:
        r = r + 8
    if 65534 <= v:
        r = r + 16
    if 65534 >= v:
        r = r + 32
    return r

k = GPIOR0.value
print(s(131070 + k))
print(s(65534 + k))
print(s(65530 + k))
print(u(131070 + k))
print(u(65534 + k))
print(u(65530 + k))
print("END")
