# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A generator METHOD that adds to a field of its receiver. The machine reaches the field as
# self._recv.seen; the read folded against the 0 __init__ stored, so each turn stored `0 + v` and
# the field ended at the last value (30) instead of the sum (60).
class Src:
    def __init__(self) -> None:
        self.n = 0

    def take(self) -> int:
        self.n = self.n + 10
        return self.n

    def left(self) -> int:
        return 3 - self.n // 10


class Reader:
    def __init__(self, src) -> None:
        self.src = src
        self.seen = 0

    def read(self):
        while self.src.left() > 0:
            v = self.src.take()
            self.seen = self.seen + v
            yield v


r = Reader(Src())
for x in r.read():
    print(x)
print(r.seen)
print("END")
