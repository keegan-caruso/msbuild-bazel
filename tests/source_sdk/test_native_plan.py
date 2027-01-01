"""Portable checks for the pinned System.Native Ninja projection."""

import json
from pathlib import Path
from shlex import quote
import tempfile
import unittest
from unittest.mock import patch

from msbuild.source_native import native_plan as plan


class NativePlanTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        base = Path(self.tmp.name).resolve()
        self.root = base / "source"
        self.cwd = self.root / "src/runtime/artifacts/obj/native/Release"
        self.libs = (self.root / plan.SELECTED).parent.parent
        self.selected = self.root / plan.SELECTED
        self.helper = self.libs / "helper.c"
        self.header = self.cwd / "Common/config.h"
        self.plans = base / "plan"
        self.plans.mkdir()
        for file in [self.header, self.helper, self.selected, self.libs / "verify-entrypoints.sh",
                     self.selected.parent / "entrypoints.c"]:
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_text(file.name)
        self.commands = [
            f"clang -MD -MT min/helper.c.o -MF deps -o min/helper.c.o -c {quote(str(self.helper))}",
            f"clang -DSHARED -I{quote(str(self.cwd))}/Common -o so/pal_time.c.o -c {quote(str(self.selected))}",
            f"clang -DSTATIC -o archive/pal_time.c.o -c {quote(str(self.selected))}",
            ": && ar qc minipal/libminipal.a min/helper.c.o && ranlib minipal/libminipal.a && :",
            ": && clang -shared -o System.Native/libSystem.Native.so so/pal_time.c.o minipal/libminipal.a"
            f" && cd {quote(str(self.cwd))}/System.Native && {quote(str(self.libs))}/verify-entrypoints.sh",
            ": && ar qc System.Native/libSystem.Native.a archive/pal_time.c.o && :",
        ]

    def _evaluate(self, args, *, cwd, text):
        self.assertEqual(cwd, self.cwd)
        if args[0] == "ninja":
            self.assertEqual(args[1:], ["-t", "commands", "System.Native", "System.Native-Static"])
            return "\n".join(self.commands)
        self.assertEqual(args[-3:], ["-MM", "-MT", "unit"])
        self.assertNotIn("-o", args)
        self.assertNotIn("-MF", args)
        self.assertNotIn("-MD", args)
        generated = " " + chr(92) + "\n Common/config.h" if "-DSHARED" in args else ""
        return "unit: " + quote(args[-4]) + generated + "\n"

    def test_compilation_closures_and_relocation(self):
        with patch.object(plan.subprocess, "check_output", self._evaluate):
            plan.project(self.root, self.cwd, self.plans)
        shared = self.plans / "selected/shared/pal_time.c.o"
        static = self.plans / "selected/static/pal_time.c.o"
        self.assertEqual((self.plans / "common/minipal/helper.c.o/source.c").read_text(), "helper.c")
        self.assertFalse((static / "files").exists())
        self.assertEqual((shared / "files" / self.header.relative_to(self.root)).read_text(), "config.h")
        for path in self.plans.rglob("command.json"):
            self.assertNotIn(str(self.root), path.read_text())
        self.assertIn("-DSTATIC", json.loads((static / "command.json").read_text())["args"])

        root = self.root.parent / "sandbox"
        edited = self.root.parent / "edit.c"
        edited.write_text("new implementation")
        obj = self.root.parent / "objects/pal_time.c.o"
        obj.parent.mkdir()

        def compile_unit(args, *, cwd, check):
            self.assertEqual(cwd, root / self.cwd.relative_to(self.root))
            self.assertEqual((cwd / "Common/config.h").read_text(), "config.h")
            self.assertEqual(Path(args[-1]).read_text(), "new implementation")
            self.assertIn(f"-I{cwd}/Common", args)
            (cwd / args[args.index("-o") + 1]).write_text("object")

        with patch.object(plan.subprocess, "run", compile_unit):
            plan.run(shared, obj, [edited], root)
        self.assertEqual(obj.read_text(), "object")

        library = self.root.parent / "libSystem.Native.so"
        archive = self.root.parent / "libminipal.a"
        archive.write_text("helper")
        link_root = self.root.parent / "link"

        def link(args, *, cwd, check):
            if args[0] == "clang":
                self.assertEqual([(cwd / name).read_text() for name in args[-2:]], ["object", "helper"])
                (cwd / args[args.index("-o") + 1]).write_text("linked")
            else:
                self.assertEqual(Path(args[0]).read_text(), "verify-entrypoints.sh")
                self.assertEqual(cwd.name, "System.Native")

        with patch.object(plan.subprocess, "run", link):
            plan.run(self.plans / "shared", library, [archive, obj.parent], link_root)
        self.assertEqual(library.read_text(), "linked")

    def test_projection_through_symlinked_root(self):
        alias = self.root.parent / "src-link"
        try:
            alias.symlink_to(self.root, target_is_directory=True)
        except OSError as error:
            if getattr(error, "winerror", None) != 1314:
                raise
            self.skipTest("Creating a directory symlink requires Windows developer mode or privilege")
        self.commands[1] = self.commands[1].replace(str(self.root), str(alias))
        with patch.object(plan.subprocess, "check_output", self._evaluate):
            plan.main("project", alias, alias / self.cwd.relative_to(self.root), self.plans)
        for path in self.plans.rglob("command.json"):
            self.assertNotIn(str(self.root.parent), path.read_text())

    def test_unknown_mode_is_rejected_before_reading_inputs(self):
        with self.assertRaisesRegex(ValueError, "Unknown native plan mode"):
            plan.main("typo")

    def test_unexpected_ninja_edges_fail_closed(self):
        for changes in [[self.commands[0]], ["ninja -t clean"], ["clang -shared -o other.so"]]:
            with self.assertRaises(ValueError):
                plan.commands(self.commands + changes)
        with self.assertRaises(ValueError):
            plan.commands(self.commands[:-1])
