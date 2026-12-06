# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A payload of 256 and one of 60000 survive the round trip through an Optional module global.
from pymcu.types import uint8
x = None
y = None
def setup(a: uint8):
    global x, y
    x = a + 1
    y = a * 300
setup(255)
if x is not None:
    print(x)
setup(200)
if y is not None:
    print(y)
print("END")
