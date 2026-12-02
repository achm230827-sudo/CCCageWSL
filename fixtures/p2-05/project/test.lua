local artifact = assert(arg[1])
local result = assert(loadfile(artifact, "b"))()
assert(result == 42, ("unexpected build result %s"):format(tostring(result)))
print("P205_TEST compiled=1 expected=42 actual=42 passed=1")
