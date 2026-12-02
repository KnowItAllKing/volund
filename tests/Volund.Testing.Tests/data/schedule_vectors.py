"""Print the portable Schedule.Slot test vectors with Python integer arithmetic."""
from struct import pack

MASK = (1 << 64) - 1


def slot(seed, key, index):
    data = pack("<i", seed) + key.encode("utf-16le", "surrogatepass") + pack("<q", index)
    value = 0xcbf29ce484222325
    for byte in data:
        value = ((value ^ byte) * 0x100000001b3) & MASK
    for multiplier in (0xff51afd7ed558ccd, 0xc4ceb9fe1a85ec53):
        value = ((value ^ (value >> 33)) * multiplier) & MASK
    return value ^ (value >> 33)


if __name__ == "__main__":
    for case in [(0, "", 0), (42, "period", 17), (-1, "é\0🌦", -42),
                 (-2**31, "\ud800", -2**63), (2**31-1, "e\u0301", 2**63-1),
                 (1, " MiXeD ", -1)]:
        print(ascii(case), f"{slot(*case):016x}")
