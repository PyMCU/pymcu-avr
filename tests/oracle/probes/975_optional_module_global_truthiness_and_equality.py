# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# After a store of 0 the global is not None, is falsy, and equals 0.
x = None
def set0():
    global x
    x = 0
set0()
if x is None:
    print("is-none")
else:
    print("not-none")
if x:
    print("truthy")
else:
    print("falsy")
if x == 0:
    print("eq0")
else:
    print("ne0")
print("END")
