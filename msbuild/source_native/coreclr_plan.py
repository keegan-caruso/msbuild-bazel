#!/usr/bin/python3
"""Project JIT and VM linker edges and their directly linked translation units."""

import hashlib
import json
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tempfile

from native_plan import ROOT, dependencies, stage


def ninja(cwd, tool, *targets):
    return subprocess.check_output(["ninja", "-t", tool, *targets], cwd=cwd, text=True).splitlines()


def model(lines, library):
    """Match by full object path. A VM link includes several copies of _version.c.o."""
    objects = {}
    link = None
    for line in lines:
        if " -o " not in line:
            continue
        args = shlex.split(line)
        output = args[args.index("-o") + 1]
        if output == library:
            if link or args[:2] != [":", "&&"] or args[-2:] != ["&&", ":"] or args.count("&&") != 2:
                raise ValueError(f"Unexpected link: {line}")
            link = args[2:-2]
        elif "-c" in args and output.endswith(".o"):
            if output in objects or "&&" in args:
                raise ValueError(f"Unexpected compile: {line}")
            objects[output] = args
    if not link or "-shared" not in link:
        raise ValueError(f"No shared library command for {library}")
    return link, {word: objects[word] for word in link if word.endswith(".o")}


def key(name):
    # Distinct, short Bazel output paths without CMake's absolute _version.c.o prefix.
    return hashlib.sha256(name.encode()).hexdigest()[:16] + "-" + Path(name).name


def prepare(cwd, library, objects):
    # Request generated Ninja prerequisites including descriptors, order-only
    # generators, export scripts, precompiled headers and support archives.
    targets = {line.split(": ", 1)[0] for line in ninja(cwd, "targets", "all")}
    required = set()
    inputs = False
    owner = None
    for line in ninja(cwd, "query", library, *objects):
        if line.endswith(":") and not line.startswith(" "):
            owner = line[:-1]
            inputs = False
        elif line.startswith("  input:"):
            inputs = True
        elif not line.startswith("    "):
            inputs = False
        elif inputs:
            # Link-order aliases include whole CMake object libraries. Only
            # retain order-only generators on their constituent object edges.
            if owner == library and line.startswith("    || "):
                continue
            target = line.lstrip(" |")
            if target in targets and target not in objects:
                required.add(target)
    if not required:
        raise ValueError("Missing Ninja dependencies")
    subprocess.run(["ninja", "-j2", *sorted(required)], cwd=cwd, check=True)


def pack_pch(root, cwd, pch, output):
    """Keep each PCH and its headers as one shared input across consumers."""
    records = ninja(cwd, "deps", pch)
    if not records or "(VALID)" not in records[0]:
        raise ValueError(f"Missing PCH dependency closure for {pch}")
    inputs = {(cwd / pch).resolve()}
    for row in records[1:]:
        if row.startswith("    "):
            path = (cwd / row.strip()).resolve()
            if path.is_relative_to(root):
                inputs.add(path)
    if len(inputs) == 1:
        raise ValueError(f"No local headers for {pch}")
    subprocess.run(["tar", "--mtime=@0", "--owner=0", "--group=0", "-cf", output,
                    "-C", root, *[p.relative_to(root) for p in sorted(inputs)]], check=True)
    return inputs


def project(root, cwd, library, selected, plan):
    root = root.resolve()
    cwd = cwd.resolve()
    link, objects = model(ninja(cwd, "commands", library), library)
    prepare(cwd, library, objects)
    selected = root / "src/runtime/src/coreclr" / selected

    def normalize(value):
        return value.replace(str(root), ROOT)

    def write(folder, output, args, **values):
        data = dict(cwd=str(cwd.relative_to(root)), output=normalize(output), args=list(map(normalize, args)), **values)
        (folder / "command.json").write_text(json.dumps(data))

    for name in ("common", "selected", "pch", "link"):
        (plan / name).mkdir(parents=True, exist_ok=True)
    write(plan / "link", library, link)
    for flag in link:
        if flag.endswith(".a") or flag.startswith("-Wl,--version-script="):
            file = cwd / flag.removeprefix("-Wl,--version-script=")
            stage(file, plan / "link/files" / file.relative_to(root))
    pchs = {}
    for obj, args in objects.items():
        source = (cwd / args[args.index("-c") + 1]).resolve()
        group = "selected" if source == selected else "common"
        pool = "none"
        if "-include-pch" in args:
            pch = (cwd / args[args.index("-include-pch") + 2]).relative_to(cwd)
            pool = key(str(pch)) + ".tar"
            if pool not in pchs:
                pchs[pool] = pack_pch(root, cwd, str(pch), plan / "pch" / pool)
        folder = plan / group / pool / key(normalize(obj))
        stage(source, folder / "source")
        headers = set(dependencies(args, cwd)) - pchs.get(pool, set()) - {source}
        for path in headers:
            stage(path, folder / "files" / path.relative_to(root))
        write(folder, obj, args, source=str(source.relative_to(root)), pch_root=str(root) if pool != "none" else None)
    if len(list((plan / "selected").glob("*/*/command.json"))) != 1:
        raise ValueError(f"Expected one direct object for {selected}")


def run(mode, directory, output, inputs, root):
    data = json.loads((directory / "command.json").read_text())
    cwd = root / data["cwd"]
    dest = cwd / data["output"].replace(ROOT, str(root))
    dest.parent.mkdir(parents=True, exist_ok=True)
    files = directory / "files"
    for file in files.rglob("*"):
        if file.is_file():
            stage(file, root / file.relative_to(files))
    if mode == "compile":
        source = root / data["source"]
        pch_root = data["pch_root"]
        args = [word.replace(ROOT, pch_root or str(root)) for word in data["args"]]
        if pch_root:
            subprocess.run(["tar", "-xf", inputs[1], "-C", root], check=True)
            # Clang stores absolute include paths in PCHs. Give its VFS the
            # original names without depending on a shared writable /tmp.
            overlay = root / "headers.json"
            overlay.write_text(json.dumps({
                "version": 0, "use-external-names": False,
                "roots": [{"type": "directory-remap", "name": pch_root, "external-contents": str(root)}],
            }))
            args[args.index("-c") + 1] = str(source)
            args.extend(["-ivfsoverlay", str(overlay), f"-ffile-prefix-map={root}=/_/vmr",
                         f"-fdebug-prefix-map={root}=/_/vmr"])
        stage(inputs[0], source)
    elif mode == "link":
        # Stage each object once and preserve every argument (including
        # repeated archives) in the linker's original order.
        objects = {}
        for tree in inputs:
            for file in tree.iterdir():
                if file.name in objects:
                    raise ValueError(f"Duplicate link input: {file.name}")
                objects[file.name] = file
        for word in set(data["args"]):
            if word.endswith(".o"):
                stage(objects.pop(key(word)), cwd / word.replace(ROOT, str(root)))
            if word.startswith("--dependency-file="):
                (cwd / word.split("=", 1)[1]).parent.mkdir(parents=True, exist_ok=True)
        if objects:
            raise ValueError(f"Unused link inputs: {list(objects)}")
        args = [word.replace(ROOT, str(root)) for word in data["args"]]
    else:
        raise ValueError(f"Unexpected mode: {mode}")
    subprocess.run(args, cwd=cwd, check=True)
    shutil.copyfile(dest, output)


def main(mode, *values):
    if mode == "project":
        root, cwd, library, selected, plan = values
        project(Path(root), Path(cwd), library, selected, Path(plan))
        return
    pin, command, output, *inputs = map(Path, values)
    manifest = Path("/etc/rules-msbuild-toolchain.json")
    if hashlib.sha256(manifest.read_bytes()).hexdigest() != pin.read_text().strip():
        raise ValueError("Unexpected Debian native toolchain")
    with tempfile.TemporaryDirectory() as scratch:
        run(mode, command.parent if mode == "compile" else command, output, inputs, Path(scratch).resolve() / "source")


if __name__ == "__main__":
    main(*sys.argv[1:])
