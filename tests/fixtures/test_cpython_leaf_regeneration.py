"""Run with CPython 3.14.3: python -I -S -B <script> <off-system scratch parent>."""

import sys

if sys.implementation.name != "cpython" or sys.version_info != (3, 14, 3, "final", 0):
    raise SystemExit(f"Expected CPython 3.14.3, got {sys.implementation.name} {sys.version}")
if not (sys.flags.isolated and sys.flags.no_site and sys.dont_write_bytecode):
    raise SystemExit("Run with -I -S -B to ignore the profile and disable implicit cache writes.")
if sys.flags.optimize != 0 or sys.pycache_prefix is not None:
    raise SystemExit("Expected optimization 0 and the default cache layout.")

import argparse
import hashlib
import importlib.util
import io
import marshal
import os
from pathlib import Path
import py_compile
import stat
import tempfile
from types import CodeType


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def sha256(contents):
    return hashlib.sha256(contents).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scratch_parent", type=Path)
    parser.add_argument("--skip-rebuild", action="store_true", help="Negative control: verification must fail.")
    args = parser.parse_args()
    parent = args.scratch_parent
    system_drive = os.environ.get("SystemDrive", "")
    require(os.name == "nt" and bool(system_drive) and parent.is_absolute()
            and len(parent.drive) == 2 and parent.drive.lower() != system_drive.lower(),
            "Supply an existing scratch parent on a non-system Windows drive.")
    parent = parent.absolute()
    for ancestor in (parent, *parent.parents):
        info = ancestor.lstat()
        require(stat.S_ISDIR(info.st_mode) and not info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT,
                f"Expected an ordinary scratch directory: {ancestor}")

    fixture = Path(tempfile.mkdtemp(prefix="cpython-leaf-", dir=parent))
    print(f"Fixture: {fixture}", flush=True)
    cache = fixture / "__pycache__"
    cache.mkdir()
    source = fixture / "owned.py"
    source.write_bytes(b"MARKER = 'fixture'\nraise RuntimeError('fixture module must never execute')\n")
    stub = fixture / "owned.pyi"
    stub.write_bytes(b"MARKER: str\n")
    sibling = cache / "keep.data"
    sibling.write_bytes(b"Unclassified cache sibling\n")
    peers = (source, stub, sibling)
    before = {path: sha256(path.read_bytes()) for path in peers}

    leaf = cache / "owned.cpython-314.pyc"
    require(sys.implementation.cache_tag == "cpython-314", "Unexpected CPython cache tag.")
    print(f"CPython {sys.version.split()[0]}, tag {sys.implementation.cache_tag}", flush=True)
    source_bytes = source.read_bytes()
    expected_code = compile(source_bytes, str(source), "exec", dont_inherit=True, optimize=0)

    def compile_leaf():
        out = py_compile.compile(str(source), doraise=True, optimize=0,
                                 invalidation_mode=py_compile.PycInvalidationMode.CHECKED_HASH)
        require(Path(out) == leaf, f"Unexpected compiler output path: {out}")

    def read_leaf(stage, expected_payload=None):
        require(leaf.is_file(), f"{stage} cache leaf is missing: {leaf}")
        require(not leaf.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT,
                f"{stage} cache leaf is linked.")
        data = leaf.read_bytes()
        require(data[:4] == importlib.util.MAGIC_NUMBER and int.from_bytes(data[4:8], "little") == 3
                and data[8:16] == importlib.util.source_hash(source_bytes),
                f"{stage} cache leaf is not checked-hash bytecode for the retained source.")
        if expected_payload is None:
            # Only the seed is read immediately after our trusted producer; never run it.
            payload = io.BytesIO(data[16:])
            code = marshal.load(payload)
            require(isinstance(code, CodeType) and code == expected_code and code.co_filename == str(source)
                    and not payload.read(), f"{stage} cache payload does not match the compiled fixture.")
        else:
            require(data[16:] == expected_payload, f"{stage} cache payload differs from the trusted producer.")
        require(set(fixture.iterdir()) == {source, stub, cache} and set(cache.iterdir()) == {leaf, sibling},
                f"{stage} has unexpected fixture output.")
        return data

    def check_peers():
        for path, digest in before.items():
            require(sha256(path.read_bytes()) == digest, f"Peer bytes changed: {path}")

    compile_leaf()
    seed = read_leaf("Seed")
    # Keep the authentic checked-hash header but replace the payload with a different
    # well-formed synthetic object. Header validation must not reach a decoder.
    decoy = seed[:16] + marshal.dumps("different synthetic payload")
    leaf.write_bytes(decoy)
    try:
        read_leaf("Substituted", seed[16:])
    except RuntimeError as error:
        require(str(error) == "Substituted cache payload differs from the trusted producer.",
                f"Unexpected substituted payload refusal: {error}")
    else:
        raise RuntimeError("Substituted payload was accepted.")
    require(leaf.read_bytes() == decoy, "The rejected payload was changed.")
    check_peers()
    leaf.unlink()
    require(not os.path.lexists(leaf), f"Seed cache leaf is not absent: {leaf}")
    check_peers()
    print(f"Absent: {leaf}; peer hashes intact.", flush=True)
    if not args.skip_rebuild:
        compile_leaf()
    rebuilt = read_leaf("Rebuilt", seed[16:])
    require(rebuilt == seed, "Rebuilt cache leaf differs from seed bytes.")
    check_peers()

    # A later read-only check must be able to derive the expected bytes without
    # asking the producer to write to the inspected tree or load the observed leaf.
    replay = Path(tempfile.mkdtemp(prefix="cpython-detached-", dir=parent))
    copy = replay / source.name
    copy.write_bytes(source_bytes)

    def replay_leaf(name, display_path):
        output = replay / f"{name}.pyc"
        result = py_compile.compile(str(copy), cfile=str(output), dfile=str(display_path), doraise=True, optimize=0,
                                    invalidation_mode=py_compile.PycInvalidationMode.CHECKED_HASH)
        require(Path(result) == output, "Unexpected detached replay path.")
        return output.read_bytes()

    require(replay_leaf("expected", source) == rebuilt, "Detached replay does not match the retained cache bytes.")
    wrong_path = replay_leaf("wrong-path", copy)
    require(wrong_path[:16] == rebuilt[:16] and wrong_path[16:] != rebuilt[16:],
            "The changed display path did not isolate a payload-only difference.")
    copy.write_bytes(source_bytes + b"\nMARKER = 'different retained source'\n")
    require(replay_leaf("changed-source", source)[:16] != rebuilt[:16],
            "Changed retained source matched the previous cache header.")
    require(read_leaf("After detached replay", seed[16:]) == rebuilt, "Detached replay changed the original leaf.")
    check_peers()
    print("Refused: valid checked-hash header with substituted payload; peer hashes intact.", flush=True)
    print(f"Matched: detached replay under {replay}; wrong path and changed source refused; original tree intact.", flush=True)
    print(f"PASS: restored {leaf.name} ({len(rebuilt)} bytes; SHA256 {sha256(rebuilt)}); unchanged peers.")


if __name__ == "__main__":
    main()
