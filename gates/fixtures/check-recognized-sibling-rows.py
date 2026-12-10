#!/usr/bin/env python3
"""Check metadata-only overloads without rooting them in the managed driver."""

import ast
from pathlib import Path
import re
import sys

out = Path(sys.argv[1])
header = (out / "generated.h").read_text(encoding="utf-8")
cpp = "\n".join(path.read_text(encoding="utf-8") for path in out.glob("generated*.cpp"))
pool_source = re.search(r"extern const char md_name_pool\[\] =\s*(.*?)\n;", cpp, re.S)
if not pool_source:
    raise SystemExit("generated metadata name pool is absent")
pool = b"".join(ast.literal_eval(literal).encode("utf-8") for literal in
                re.findall(r'"(?:[^"\\]|\\.)*"', pool_source[1])) + b"\0"
offsets = {name: int(offset) for name, offset in
           re.findall(r"(md_name_\d+) = md_name_pool \+ (\d+);", header)}


def rows(symbol):
    table = re.search(rf"\b{symbol}\[\] = \{{\n(.*?)^\}};", cpp, re.M | re.S)
    if not table:
        raise SystemExit(f"metadata table is absent: {symbol}")
    return re.findall(r"^\s*\{\s*(.*?)\s*\},$", table[1], re.M)


def name_value(symbol):
    start = offsets[symbol]
    return pool[start:pool.index(b"\0", start)].decode("utf-8")


def parameter_types(table, count):
    if count == 0:
        return ()
    # The fixture uses ordinary native rows, whose handles point to a generated pool.
    entries = rows("md_native_" + table)
    return tuple(entry.split(",", 1)[0] for entry in entries[:count])


for owner, method, expected in (
    ("Lookups", "Echo", ("&dn2cpp_int32_type",)),
    ("Mixer", "Mix", ("&dn2cpp_string_type", "&dn2cpp_int32_type")),
    ("Joins", "Unpicked", ()),
    ("Defaulted", "Other", ()),
):
    qualified = "RecognizedReflection_" + owner
    matches = 0
    for row in rows("md_native_methtab_" + qualified):
        match = re.match(r"(md_name_\d+), (&\w+), (&\w+), (\w+), (\d+)LL, "
                         r"\d+LL, -?\d+LL, 0, 0,", row)
        if not match:
            continue
        name, declaring, result, params, count = match.groups()
        if (name_value(name) == method
                and declaring == "&ti_" + qualified and result == "&dn2cpp_string_type"
                and int(count) == len(expected) and parameter_types(params, int(count)) == expected):
            matches += 1
    if matches != 1:
        raise SystemExit(f"expected one metadata-only row for {owner}.{method}{expected}, found {matches}")


# Data discovery must not make the applied attribute instantiable. The native
# row retains the omitted setter's name, not its argument value or display text.
attributes = rows("md_native_attrtab_RecognizedReflection_LateLabeled")
attribute = re.fullmatch(r"&ti_RecognizedReflection_LateLabelAttribute, 0, "
                         r"&ti_RecognizedReflection_LateLabelAttribute, (md_name_\d+), 0, 0",
                         attributes[0]) if len(attributes) == 1 else None
if attribute is None or name_value(attribute[1]) != "set_Weight":
    raise SystemExit("LateLabeled must keep the attribute row without admitting its Weight setter")
