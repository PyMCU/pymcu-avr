# expect: match
# doc: https://github.com/PyMCU/PyMCU/issues/513
# The control for 400-405. It is the same program with `last is None or` removed, so
# `last` may be None where `pos != last` reads it. The comparison of a possibly-None
# local with a number is decided at run time (None != number is True), and the first
# pass through the loop must count, so the output is the same as CPython's.
from pymcu.chips.atmega328p import GPIOR0


def scan(n):
    last = None
    i = 0
    total = 0
    while i < n:
        pos = (i // 2) * 2 + GPIOR0.value
        if pos != last:
            total = total + 1
            last = pos
        i = i + 1
    return total


print(scan(4))
print("END")
