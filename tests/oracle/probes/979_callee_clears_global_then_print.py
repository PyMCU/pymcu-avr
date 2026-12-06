# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A callee stores None into the global after an is not None test; printing it gives None.
x = None
def put():
    global x
    x = 6
def clr():
    global x
    x = None
put()
if x is not None:
    clr()
    print(x)
print("END")
