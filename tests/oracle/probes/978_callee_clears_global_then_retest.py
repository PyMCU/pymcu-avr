# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A callee stores None into the global after an is not None test; the re-test sees None.
x = None
def put():
    global x
    x = 6
def clear():
    global x
    x = None
put()
if x is not None:
    clear()
    if x is None:
        print("cleared")
    else:
        print(x)
print("END")
