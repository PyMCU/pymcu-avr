# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# Before any store the global is None: == 0 is false, != 0 is true, it is falsy and not x holds.
x = None
def set0():
    global x
    x = 0
if x == 0:
    print("eq0")
else:
    print("ne0")
if x != 0:
    print("ne")
else:
    print("not-ne")
if x:
    print("truthy")
else:
    print("falsy")
if not x:
    print("not-x")
else:
    print("x-set")
set0()
print("END")
