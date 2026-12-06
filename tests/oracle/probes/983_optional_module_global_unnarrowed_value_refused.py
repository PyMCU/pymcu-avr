# expect: refuse may be None here; narrow it first
# doc: https://docs.pymcu.org/roadmap/#language
# A module global that may be None is stored to a register without a narrowing test; the compiler refuses the un-narrowed read.
from pymcu.chips.atmega328p import PORTB
x = None
def put():
    global x
    x = 6
put()
PORTB.value = x
print("END")
