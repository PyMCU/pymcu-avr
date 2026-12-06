# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A module global that starts as None and is stored a number from a function, then None again, tested with is None.
from pymcu.types import uint8
x = None
def setup(a: uint8):
    global x
    x = a + 1
def clear():
    global x
    x = None
def use():
    if x is None:
        print("none")
    else:
        print(x)
use()
setup(4)
use()
setup(255)
use()
clear()
use()
print("END")
