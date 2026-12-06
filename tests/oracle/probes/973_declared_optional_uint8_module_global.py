# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# Optional[uint8] module global: the stored value 0 is not None, and a store of None clears it.
from typing import Optional
from pymcu.types import uint8
x: Optional[uint8] = None
def setup(a: uint8):
    global x
    x = a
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
setup(0)
use()
clear()
use()
print("END")
