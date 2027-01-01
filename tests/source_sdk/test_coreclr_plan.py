"""Portable checks for CoreCLR's ordered object, PCH and library edges."""

import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path("msbuild/source_native").resolve()))
import coreclr_plan as plan


class CoreClrPlanTests(unittest.TestCase):
    def test_distinct_objects_and_repeated_archives(self):
        library = "jit/libclrjit.so"
        direct = ["a/config.cpp.o", "b/config.cpp.o"]
        support = ["foo.a", "bar.a", "foo.a"]
        commands = [
            "clang++ -o a/config.cpp.o -c /src/a/config.cpp",
            "clang++ -o b/config.cpp.o -c /src/b/config.cpp",
            "clang++ -o unrelated.o -c /src/support.cpp",
            ": && clang++ -shared -o " + library + " " + " ".join(direct + support) + " && :",
        ]
        link, objects = plan.model(commands, library)
        self.assertEqual(list(objects), direct)
        self.assertEqual(link[-3:], support)
        with self.assertRaises(ValueError):
            plan.model(commands + [commands[0]], library)
        with self.assertRaises(ValueError):
            plan.model(commands[:-1], library)

        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch)
            (root / "command.json").write_text(json.dumps(dict(cwd="build", output=library, args=link)))
            tree = root / "objects"
            tree.mkdir()
            for obj in reversed(direct):
                (tree / plan.key(obj)).write_text(obj)

            def check_link(argv, *, cwd, check):
                self.assertEqual(argv, link)
                self.assertEqual([(cwd / item).read_text() for item in argv[-5:-3]], direct)
                (cwd / library).write_text("linked")

            with patch.object(plan.subprocess, "run", check_link):
                plan.run("link", root, root / "linked", [tree], root / "stage")
            self.assertEqual((root / "linked").read_text(), "linked")

    def test_generated_prerequisites_only(self):
        def evaluate(cwd, tool, *args):
            if tool == "targets":
                return ["lib.so: LINK", "all_units: phony", "unit.o: COMPILE", "gen: CUSTOM_COMMAND", "common.a: AR", "header.pch: PCH"]
            self.assertEqual((tool, args), ("query", ("lib.so", "unit.o")))
            return [
                "lib.so:", "  input: LINK", "    unit.o", "    | common.a", "    || all_units", "  outputs:", "    other",
                "unit.o:", "  input: COMPILE", "    /src/unit.cpp", "    | header.pch", "    || gen",
                "  outputs:", "    lib.so",
            ]

        with patch.object(plan, "ninja", evaluate), patch.object(plan.subprocess, "run") as run:
            plan.prepare(Path("obj"), "lib.so", ["unit.o"])
        run.assert_called_once_with(["ninja", "-j2", "common.a", "gen", "header.pch"], cwd=Path("obj"), check=True)

    def test_cdac_only_requires_the_data_object(self):
        descriptor = "vm/contract-descriptor.c"

        def evaluate(cwd, tool, *args):
            if tool == "targets":
                return ["lib.so: LINK", "headers: phony", descriptor + ": CUSTOM_COMMAND", "data.o: CXX", "vm: phony"]
            if tool == "commands":
                self.assertEqual(args, ("-s", descriptor))
                return ["cd /obj && /sdk/dotnet /bin/cdac-build-tool.dll compose data.o"]
            return {
                ("lib.so", "unit.o"): ["lib.so:", "  input: LINK", "    unit.o", "unit.o:",
                                       "  input: CXX", "    || headers"],
                ("headers",): ["headers:", "  input: phony", "    || " + descriptor],
                (descriptor,): [descriptor + ":", "  input: CUSTOM_COMMAND", "    data.o", "    || vm"],
            }[args]

        with patch.object(plan, "ninja", evaluate), patch.object(plan.subprocess, "run") as run:
            plan.prepare(Path("obj"), "lib.so", ["unit.o"])
        self.assertEqual([c.args[0] for c in run.call_args_list],
                         [["ninja", "-j2", "data.o"], ["/sdk/dotnet", "/bin/cdac-build-tool.dll", "compose", "data.o"]])

    def test_pch_can_move_between_sandboxes(self):
        with tempfile.TemporaryDirectory() as scratch:
            base = Path(scratch).resolve()
            source = base / "edit.cpp"
            source.write_text("replacement")
            pch = base / "header.pch.tar"
            pch.touch()
            root = base / "stage"
            args = ["clang++", "-I@VMR@/debug/debug-pal/../../pal/inc", "-Xclang", "-include-pch", "-Xclang",
                    "@VMR@/obj/header.pch", "-o", "unit.o", "-c", "@VMR@/unit.cpp"]
            data = dict(cwd="obj", output="unit.o", args=args, source="unit.cpp", virtual_root="/configure")
            (base / "command.json").write_text(json.dumps(data))

            def check_command(argv, *, check, cwd=None):
                if argv[0] == "tar":
                    self.assertEqual(argv, ["tar", "-xf", pch, "-C", root])
                    return
                self.assertEqual((root / "unit.cpp").read_text(), "replacement")
                self.assertTrue((root / "debug/debug-pal").is_dir())
                self.assertIn("/configure/obj/header.pch", argv)
                self.assertIn(str(root / "unit.cpp"), argv)
                self.assertNotIn("-fno-validate-pch", argv)
                file = Path(argv[argv.index("-ivfsoverlay") + 1])
                mapping = json.loads(file.read_text())["roots"][0]
                self.assertEqual((mapping["name"], mapping["external-contents"]), ("/configure", str(root)))
                (cwd / "unit.o").write_text("compiled")

            with patch.object(plan.subprocess, "run", check_command):
                plan.run("compile", base, base / "unit.o", [source, pch], root)
            self.assertEqual((base / "unit.o").read_text(), "compiled")

    def test_generated_unity_source_needs_mapping_without_pch(self):
        with tempfile.TemporaryDirectory() as scratch:
            base = Path(scratch).resolve()
            root = base / "stage"
            source = base / "unity.cxx"
            source.write_text('#include "/configure/file.cpp"')
            args = ["clang++", "-o", "unit.o", "-c", "@VMR@/unity.cxx"]
            data = dict(cwd="obj", output="unit.o", args=args, source="unity.cxx", virtual_root="/configure")
            (base / "command.json").write_text(json.dumps(data))

            def check_command(argv, *, check, cwd):
                self.assertEqual((root / source.name).read_text(), source.read_text())
                self.assertIn("-ivfsoverlay", argv)
                (cwd / "unit.o").write_text("compiled")

            with patch.object(plan.subprocess, "run", check_command):
                plan.run("compile", base, base / "unit.o", [source], root)
            self.assertEqual((base / "unit.o").read_text(), "compiled")
