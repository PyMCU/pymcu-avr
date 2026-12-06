# expect: match
# doc: https://docs.pymcu.org/roadmap/#language
# `x and 3` used as a value when x holds a number: CPython yields 3 and so does the tagged global.
x = None
def put():
    global x
    x = 6
put()
y = x and 3
print(y)
print("END")
