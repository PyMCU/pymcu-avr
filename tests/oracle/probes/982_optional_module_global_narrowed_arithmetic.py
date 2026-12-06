# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# Inside an is not None branch the global is a number and takes part in arithmetic.
from pymcu.types import uint8
x = None
def put():
    global x
    x = 6
put()
if x is not None:
    y = x + 1
    print(y)
print("END")
