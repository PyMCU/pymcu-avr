# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# list.clear() on a heap list: the length goes to zero and the list takes appends again.
xs = []
xs.append(3)
xs.append(4)
print(len(xs))
xs.clear()
print(len(xs))
xs.append(9)
print(len(xs))
print(xs[0])
print("END")
