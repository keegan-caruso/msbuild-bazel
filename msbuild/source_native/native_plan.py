#!/usr/bin/python3
"""Project the verified VMR's evaluated System.Native Ninja graph into Bazel inputs."""

import hashlib
import json
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tempfile


LIBRARIES = {
    "System.Native/libSystem.Native.so": "shared",
    "System.Native/libSystem.Native.a": "static",
    "minipal/libminipal.a": "minipal",
}
SELECTED = Path("src/runtime/src/native/libs/System.Native/pal_time.c")
ROOT = "@VMR@"


def commands(lines):
    """Join the linker's ordered object lists with Ninja's exact compile commands."""
    objects = {}
    links = {}
    for line in lines:
        words = shlex.split(line)
        if "-c" in words:
            output = words[words.index("-o") + 1]
            if output in objects:
                raise ValueError(f"Duplicate compile output: {output}")
            objects[output] = words
        else:
            outputs = [name for name in LIBRARIES if name in words]
            # The shared link also consumes libminipal.a.
            if "-shared" in words:
                outputs = [words[words.index("-o") + 1]]
            if len(outputs) != 1 or outputs[0] in links:
                raise ValueError(f"Unexpected Ninja command: {line}")
            links[outputs[0]] = words
    if links.keys() != LIBRARIES.keys():
        raise ValueError(f"Expected the System.Native and minipal links, got {list(links)}")
    return objects, links


def dependencies(command, cwd):
    # Leave system headers in the pinned toolchain. Ask Clang to preprocess
    # the actual TU with the generated headers, flags and target defines.
    args = iter(command)
    scan = []
    for word in args:
        if word in ("-MF", "-MT", "-o"):
            next(args)
        elif word not in ("-MD", "-c"):
            scan.append(word)
    result = subprocess.check_output(scan + ["-MM", "-MT", "unit"], cwd=cwd, text=True)
    if not result.startswith("unit:"):
        raise ValueError(f"Invalid Clang dependency listing: {result}")
    return [(cwd / name).resolve() for name in shlex.split(result[5:].replace("\\\n", " "))]


def stage(src, dest):
    dest.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(src, dest)


def project(root, cwd, plan):
    # Ninja can mix the shell's logical PWD with canonical CMake paths.
    logical_root = str(root.absolute())
    root = root.resolve()
    cwd = cwd.resolve()
    prefixes = sorted({logical_root, str(root)}, key=len, reverse=True)

    def relocate(value):
        for prefix in prefixes:
            value = value.replace(prefix, ROOT)
        return value

    lines = subprocess.check_output(
        ["ninja", "-t", "commands", "System.Native", "System.Native-Static"], cwd=cwd, text=True
    ).splitlines()
    objects, links = commands(lines)

    def write(directory, args, output, source=None):
        # Scrub configure-time paths including CMake's absolute _version.c.o path.
        data = dict(
            cwd=str(cwd.relative_to(root)),
            args=[relocate(arg) for arg in args],
            output=relocate(output),
            source=source,
        )
        (directory / "command.json").write_text(json.dumps(data))

    for output, link in links.items():
        group = LIBRARIES[output]
        folder = plan / group
        folder.mkdir(exist_ok=True)
        if group == "shared":
            # Retain the VMR's post-link export check.
            for name in ("verify-entrypoints.sh", "System.Native/entrypoints.c"):
                path = Path("src/runtime/src/native/libs") / name
                stage(root / path, folder / "files" / path)
        write(folder, link, output)
        for obj in (word for word in link if word.endswith(".o")):
            command = objects.pop(obj)
            source = (cwd / command[command.index("-c") + 1]).resolve()
            path = source.relative_to(root)
            directory = plan / ("selected" if path == SELECTED else "common") / group / Path(obj).name
            directory.mkdir(parents=True)
            stage(source, directory / "source.c")
            for header in dependencies(command, cwd):
                if header != source:
                    stage(header, directory / "files" / header.relative_to(root))
            write(directory, command, obj, str(path))
    if objects:
        raise ValueError(f"Unconsumed object files: {list(objects)}")
    for group in ("shared", "static"):
        if not (plan / "selected" / group / "pal_time.c.o").is_dir():
            raise ValueError(f"Missing {group} pal_time.c compile action")


def run(directory, dest, inputs, root):
    data = json.loads((directory / "command.json").read_text())
    args = [word.replace(ROOT, str(root)) for word in data["args"]]
    cwd = root / data["cwd"]
    output = cwd / data["output"].replace(ROOT, str(root))
    output.parent.mkdir(parents=True, exist_ok=True)
    files = directory / "files"
    for path in files.rglob("*"):
        if path.is_file():
            stage(path, root / path.relative_to(files))
    if data["source"]:
        stage(inputs[0], root / data["source"])
    else:
        # Reconstitute original paths without changing link order or archive names.
        paths = {}
        for item in inputs:
            for file in item.iterdir() if item.is_dir() else [item]:
                if file.name in paths:
                    raise ValueError(f"Duplicate link input: {file.name}")
                paths[file.name] = file
        for word in args:
            if word.endswith(".o") or (word == "minipal/libminipal.a" and word != data["output"]):
                stage(paths.pop(Path(word).name), cwd / word)
        if paths:
            raise ValueError(f"Unconsumed link inputs: {list(paths)}")
        if data["output"].endswith(".so"):
            (root / "src/runtime/src/native/libs/verify-entrypoints.sh").chmod(0o755)
            (cwd / "System.Native/CMakeFiles/System.Native.dir").mkdir(parents=True, exist_ok=True)
    # Ninja's pinned recipes are simple command chains. No shell evaluation.
    command = []
    for word in args + ["&&"]:
        if word != "&&":
            command.append(word)
        else:
            if command[0] == "cd":
                cwd = cwd / command[1]
            elif command != [":"]:
                subprocess.run(command, cwd=cwd, check=True)
            command = []
    shutil.copyfile(output, dest)


def main(mode, *values):
    if mode == "project":
        project(*map(Path, values))
        return
    if mode not in ("compile", "link"):
        raise ValueError(f"Unknown native plan mode: {mode}")
    pin, command, output, *inputs = map(Path, values)
    manifest = Path("/etc/rules-msbuild-toolchain.json")
    if hashlib.sha256(manifest.read_bytes()).hexdigest() != pin.read_text().strip():
        raise ValueError("Unexpected Debian native toolchain")
    with tempfile.TemporaryDirectory() as tmp:
        directory = command.parent if mode == "compile" else command
        run(directory, output, inputs, Path(tmp).resolve() / "source")


if __name__ == "__main__":
    main(*sys.argv[1:])
