# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A list FIELD that starts as `[]` and grows: the literal is a heap list, as it is when it is bound
# to a local. The field was refused ("needs a declared size"). adafruit_irremote's decoder keeps its
# partial message that way: append while pulses are short, hand the list to a function, clear it.
class Collector:
    def __init__(self, limit: int = 100) -> None:
        self.limit = limit
        self._unparsed = []

    def feed(self, pulse: int) -> int:
        if pulse <= self.limit:
            self._unparsed.append(pulse)
            return 0
        total = summarize(self._unparsed)
        self._unparsed.clear()
        return total

    def pending(self) -> int:
        return len(self._unparsed)


def summarize(xs: list) -> int:
    t = 0
    for i in range(len(xs)):
        t = t + xs[i]
    return t


c = Collector(50)
print(c.feed(10))
print(c.feed(20))
print(c.pending())
print(c.feed(200))
print(c.pending())
print(c.feed(5))
print(c.feed(300))
print(c.pending())
print("END")
