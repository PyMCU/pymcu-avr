# expect: refuse only an integer or bool module global can be None
# doc: https://docs.pymcu.org/roadmap/#language
# None mixed with a float in one global shared between functions has no tag slot; the compiler refuses.
x = None
def put():
    global x
    x = 1.5
put()
print("END")
