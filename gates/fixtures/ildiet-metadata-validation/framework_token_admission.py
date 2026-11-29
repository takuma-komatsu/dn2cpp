"""A concrete reachable framework token keeps a callable default constructor."""
import re
import subprocess
import sys
from pathlib import Path

probe, cli, corelib, output = (Path(x).resolve() for x in sys.argv[1:])
output.mkdir(parents=True, exist_ok=True)
fixture = output / "TokenConstructors.dll"
subprocess.run(["dotnet", "exec", str(probe), "--create-framework-token-fixture", str(fixture)], check=True)


def callable_default(text, suffix):
    table = re.search(r"md_native_ctortab_" + suffix + r"\[\]\s*=\s*\{(.*?)\n\};", text, re.S)
    # The member row must expose both an executable target and an invoker.
    return table is not None and re.search(
        r", 0LL, \d+LL, -1LL, \(void\*\)&[^,]+, \(void\*\)&inv_", table[1]) is not None


# Low admits framework tokens through the same type-wide predicate as Medium.
for level in ("high", "medium"):
    generated = output / level
    subprocess.run(["dotnet", "exec", str(cli), str(fixture), "-r", str(corelib),
                    "--stripping-level", level, "--no-metadata-compression", "-o", str(generated)], check=True)
    text = "\n".join(file.read_text(encoding="utf-8") for file in generated.glob("generated*.cpp"))
    assert callable_default(text, r"System_Collections_Generic_Dictionary_String_UInt32") == (level != "high"), \
        f"{level}: wrong callable default constructor for the closed framework token"
    assert "ty_System_Collections_Generic_Queue_UInt32" in text, f"{level}: signature-only control did not form"
    assert not callable_default(text, r"System_Collections_Generic_Queue_UInt32"), \
        f"{level}: open token or signature-only reference kept a closed constructor"

print("framework-token-ctors=medium;high-and-open-or-signature-only=unchanged")
