# expect: match
# doc: https://github.com/PyMCU/PyMCU/issues/525
# `a < b` with an int8 on the left and a RUNTIME uint8 on the right must compare 200 as 200,
# not as the signed byte -56: CPython answers True and so must the emulator.
#
# The two directions are both here because `a < b` and `b > a` are the same question about
# the same two operands, so they must agree with each other as well as with CPython.
#
# The `if` is the same comparison lowered as a condition. Value position and condition
# position are two independent lowerings, the same split as #513, and both must answer True.
#
# 041_signed_unsigned_compare is this probe's ancestor, but it compares `a: int8 = -1`
# against a LITERAL `b: uint8 = 200`: the folder answers and the comparison it is named for
# never runs. Here b is not foldable, so the comparison reaches the backend.
from pymcu.types import int8, uint8
from pymcu.chips.atmega328p import GPIOR0

a: int8 = -1
b: uint8 = 200 + GPIOR0.value

print(a < b)
print(b > a)
if a < b:
    print(1)
else:
    print(0)
print("END")
