# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A module global that starts as a number and a function stores None into it.
x = 5
def clear():
    global x
    x = None
def use():
    if x is None:
        print("none")
    else:
        print(x)
use()
clear()
use()
print("END")
