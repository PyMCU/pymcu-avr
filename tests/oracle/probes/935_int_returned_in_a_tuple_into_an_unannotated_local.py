# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# An unannotated local that receives an int returned in a tuple and is printed. The print widens the
# local to 32 bits, while the callee wrote the return slot at the width of its own arithmetic.
from typing import Tuple


def step(d: int) -> Tuple[int, int]:
    return d + 1, d * 1000


diff = 300
count = 0
count, diff = step(diff)
print(count)
print(diff)
print("END")
