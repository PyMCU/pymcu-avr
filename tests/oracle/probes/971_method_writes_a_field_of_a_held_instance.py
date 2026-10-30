# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A method that assigns straight into a field of an instance it holds, called in a loop. Only a
# method CALL on the held instance was counted as a write, so the loop kept folding the read of
# that field against the value __init__ stored and the field ended at the last addend.
class Inner:
    def __init__(self) -> None:
        self.x = 0


class Outer:
    def __init__(self, inner) -> None:
        self.inner = inner

    def bump(self, v: int) -> None:
        self.inner.x = self.inner.x + v


inner = Inner()
o = Outer(inner)
for i in range(3):
    o.bump(10)
print(inner.x)
n = 0
while n < 3:
    o.bump(1)
    n = n + 1
print(inner.x)
print("END")
