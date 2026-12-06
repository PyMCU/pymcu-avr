# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A module-level conditional store decides whether the global is None or a number.
from pymcu.chips.atmega328p import GPIOR0
x = None
y = None
if GPIOR0.value != 0:
    x = 7
if GPIOR0.value == 0:
    y = 7
if x is None:
    print("none")
else:
    print(x)
if y is None:
    print("none")
else:
    print(y)
print("END")
