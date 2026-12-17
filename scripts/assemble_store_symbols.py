"""Assemble a StoreUpload from the distributable MSIX and its matching native PDBs.

The SDK can put the managed intermediate PDB and a pre-native MSIX in
the upload even when the final MSIX on disk is complete. Validate the exact
CodeView identities and bytes before publishing either archive locally.
"""
import argparse
import hashlib
from pathlib import Path
import struct
import tempfile
import zipfile


PRODUCT_MODULES = ("DeskBox.exe", "DeskBox.ThumbnailProxy.exe", "deskbox_native.dll",
                   "deskbox_shell_ext.dll", "deskbox_qjs.dll")


def u32(data, offset):
    return struct.unpack_from("<I", data, offset)[0]


def pdb_identity(path):
    # MSF 7.00 stream #1 holds the PDB age and GUID (offsets 8 and 12).
    with path.open("rb") as source:
        header = source.read(56)
        if not header.startswith(b"Microsoft C/C++ MSF 7.00"):
            raise ValueError(f"Not a native PDB: {path}")
        size, length = u32(header, 32), u32(header, 44)

        def block(number):
            source.seek(size * number)
            return source.read(size)

        def blocks(n):
            return 0 if n == 0xffffffff else (n + size - 1) // size

        indices = block(u32(header, 52))
        directory = b"".join(block(u32(indices, 4 * i)) for i in range(blocks(length)))[:length]
        offset = 4 * (1 + u32(directory, 0) + blocks(u32(directory, 4)))
        info = block(u32(directory, offset))
        return info[12:28] + info[8:12]


def pe_identity(data):
    pe = u32(data, 60)
    opt = pe + 24
    if data[pe:pe+4] != b"PE\0\0" or data[opt:opt+2] != b"\x0b\x02":
        raise ValueError("Expected PE32+ image")
    debug = opt + 112 + 6 * 8
    rva = u32(data, debug)
    sections = opt + struct.unpack_from("<H", data, pe + 20)[0]
    for i in range(struct.unpack_from("<H", data, pe + 6)[0]):
        section = sections + 40 * i
        va = u32(data, section + 12)
        if va <= rva < va + u32(data, section + 16):
            pos = u32(data, section + 20) + rva - va
            for entry in range(pos, pos + u32(data, debug + 4), 28):
                if u32(data, entry + 12) == 2:
                    start = u32(data, entry + 24)
                    if data[start:start+4] == b"RSDS":
                        return data[start+4:start+24]
    raise ValueError("Missing CodeView record")


def digest(stream):
    result = hashlib.sha256()
    for chunk in iter(lambda: stream.read(1024 * 1024), b""):
        result.update(chunk)
    return result.digest()


def archive(path, files, compression):
    with zipfile.ZipFile(path, "w", compression=compression) as out:
        for file in files:
            out.write(file, file.name)
    with zipfile.ZipFile(path) as check:
        for file in files:
            with check.open(file.name) as actual, file.open("rb") as expected:
                if digest(actual) != digest(expected):
                    raise ValueError(f"Archive mismatch: {file.name}")


def assemble(msix, publish, symbols, upload):
    files = []
    with zipfile.ZipFile(msix) as app:
        for name in PRODUCT_MODULES:
            image = app.read(name)
            pdb = (publish / name).with_suffix(".pdb")
            with (publish / name).open("rb") as binary:
                if digest(binary) != hashlib.sha256(image).digest() or pe_identity(image) != pdb_identity(pdb):
                    raise ValueError(f"Store package and native symbols differ: {name}")
            files.append(pdb)
    with tempfile.TemporaryDirectory(dir=upload.parent) as scratch:
        sym = Path(scratch) / symbols.name
        combined = Path(scratch) / upload.name
        archive(sym, files, zipfile.ZIP_DEFLATED)
        archive(combined, [msix, sym], zipfile.ZIP_STORED)
        sym.replace(symbols)
        combined.replace(upload)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ("msix", "publish", "symbols", "upload"):
        parser.add_argument(argument, type=Path)
    args = parser.parse_args()
    assemble(args.msix, args.publish, args.symbols, args.upload)
