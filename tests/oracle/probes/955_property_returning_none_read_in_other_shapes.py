# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# The same None, read through a property in the other places a program reads one: a truth test, a
# `not`, a local of a function, a value returned on from a function, and a property of an object
# held in a field of another.
class Cpu:
    @property
    def arch(self):
        return None

    @property
    def mhz(self):
        return 16


class Board:
    def __init__(self):
        self.cpu = Cpu()

    def arch(self):
        a = self.cpu.arch
        return a


def first(c: Cpu):
    return c.arch


def local():
    c = Cpu()
    a = c.arch
    if a is None:
        return 1
    return 2


cpu = Cpu()
if cpu.arch:
    print("truthy")
else:
    print("falsy")
print(not cpu.arch)
print(local())
r = first(cpu)
print(r is None)
b = Board()
v = b.cpu.arch
print(v is None)
print(b.arch() is None)
print(b.cpu.mhz)
print("END")
