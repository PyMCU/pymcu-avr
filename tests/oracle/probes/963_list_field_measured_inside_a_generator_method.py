# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# A heap list held in a field, grown and measured inside a generator METHOD. The machine keeps the
# method's `self` as its `_recv`, so the list is `self._recv._xs`; len() of it did not find the list
# (adafruit_irremote's NonblockingGenericDecode.read keeps its partial message that way).
class Collector:
    def __init__(self) -> None:
        self._xs = []

    def run(self, n: int):
        for i in range(n):
            self._xs.append(i + 5)
            yield len(self._xs)
        self._xs.clear()
        yield len(self._xs)


c = Collector()
for k in c.run(3):
    print(k)
print("END")
