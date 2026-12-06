# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# Negative payloads through an Optional module global: uint8 wrap-around to a wider value and an int8 result.
from pymcu.types import uint8, int8
x = None
y = None
def setup(a: uint8, b: int8):
    global x, y
    x = a - 5
    y = b - 5
setup(2, 2)
if x is not None:
    print(x)
if y is not None:
    print(y)
print("END")
