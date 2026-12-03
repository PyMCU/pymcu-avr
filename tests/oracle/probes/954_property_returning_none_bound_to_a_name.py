# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A property whose getter returns None, read into a name: the name is None, as it is when the same
# getter is an ordinary method. The binding lost it, so `x is None` answered False and printing x
# showed the byte 255. (microcontroller.cpu.architecture is None where a build has no .mpy loader.)
class P:
    @property
    def nothing(self):
        return None

    @property
    def something(self):
        return 5

    def method_nothing(self):
        return None


p = P()
x = p.nothing
print(x is None)
print(x is not None)
if x is None:
    print("none")
else:
    print("some")
print(x)
y = p.something
print(y is None)
print(p.nothing is None)
z = p.method_nothing()
print(z is None)
print("END")
