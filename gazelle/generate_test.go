package msbuild

import (
	"slices"
	"strings"
	"testing"

	"github.com/bazel-contrib/bazel-gazelle/v2/config"
	"github.com/bazel-contrib/bazel-gazelle/v2/language"
	"github.com/bazel-contrib/bazel-gazelle/v2/rule"
	"github.com/bazel-contrib/bazel-gazelle/v2/testtools"
	"github.com/bazel-contrib/bazel-gazelle/v2/walk"
)

func generate(r report, o options, f *rule.File) (language.GenerateResult, error) {
	w, err := planRules(r, o)
	if err != nil {
		return language.GenerateResult{}, err
	}
	return w.emit("", f)
}

func fixture() report {
	return report{Directories: map[string][]project{
		"": {{Path: "dirs.proj", IsTraversal: true, ProjectReferences: []string{"App/dirs.proj", "Tests.csproj"}}},
		"App": {
			{Path: "App/dirs.proj", IsTraversal: true, ProjectReferences: []string{"App/Host.csproj"}},
			{Path: "App/Host.csproj", TargetFramework: "net11.0", OutputType: "WinExe", AssemblyName: "Tool", OutputPath: "out/app", OwnedSources: []string{"App/Host.csproj", "App/Main.cs"}, SharedSources: []string{"Custom.props", "Custom.tag"}},
		},
		"unused": {{Path: "unused/Excluded.csproj", TargetFramework: "net11.0"}},
		"tests":  {{Path: "Tests.csproj", TestProtocol: "vstest", TestRunner: map[string]string{"@nuget//:microsoft.testplatform.cli__18.13.0": "contentFiles/any/net10.0/vstest.console.dll"}, OutputType: "Library", HasPackages: true, TargetFramework: "net11.0", OwnedSources: []string{"Tests.csproj"}, SharedSources: []string{"Custom.props"}, ProjectReferences: []string{"App/Host.csproj"}}},
	}}
}

func find(t *testing.T, result language.GenerateResult, name, kind string) *rule.Rule {
	t.Helper()
	for _, r := range result.Gen {
		if r.Name() == name && r.Kind() == kind {
			return r
		}
	}
	t.Fatalf("missing %s(%s)", kind, name)
	return nil
}

func TestGenerateSharesPlanningError(t *testing.T) {
	root, cleanup := testtools.CreateFiles(t, []testtools.FileSpec{
		{Path: "BUILD.bazel", Content: "# gazelle:msbuild_mode invalid\n"},
	})
	t.Cleanup(cleanup)
	cfg := testtools.NewTestConfig(t, []config.Configurer{&config.CommonConfigurer{}, &walk.Configurer{}}, nil, []string{"-repo_root", root})
	cache := walk.NewCache(cfg)
	ext := &extension{}
	for _, rel := range []string{"App", "Library", "Tests"} {
		t.Run(rel, func(t *testing.T) {
			t.Parallel()
			_, err := ext.Generate(t.Context(), language.GenerateArgs{Config: cfg, Cache: cache, Rel: rel})
			if err == nil || !strings.Contains(err.Error(), "msbuild_mode") {
				t.Fatalf("expected invalid msbuild_mode error, got %v", err)
			}
		})
	}
}

func TestGroups(t *testing.T) {
	out, err := generate(fixture(), options{}, nil)
	if err != nil {
		t.Fatal(err)
	}
	if len(out.Gen) != 3 {
		t.Fatalf("Traversal must select only two projects, got %d targets", len(out.Gen))
	}
	app := find(t, out, "host", "msbuild_binary")
	if app.AttrString("output_type") != "WinExe" || app.AttrString("assembly_name") != "Tool" || app.AttrString("output_path") != "out/app" ||
		!slices.Equal(app.AttrStrings("shared_srcs"), []string{"Custom.props", "Custom.tag"}) || !slices.Equal(app.AttrStrings("srcs"), []string{"App/Main.cs"}) {
		t.Fatal("lost app metadata")
	}
	tests := find(t, out, "tests", "msbuild_test")
	if !slices.Equal(tests.AttrStrings("deps"), []string{":host"}) || tests.AttrString("test_protocol") != "vstest" {
		t.Fatal("lost executable edge or test protocol")
	}
	contract := find(t, out, "contract", "msbuild_contract")
	if contract.AttrString("package_lock") != "@nuget//:packages" || !slices.Equal(contract.AttrStrings("groups"), []string{":host_group", ":tests_group"}) {
		t.Fatal("wrong group contract")
	}
}

func TestWholeAndPublish(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte("# gazelle:msbuild_mode whole\n# gazelle:msbuild_publish true\n# gazelle:exclude vendor\n"))
	if err != nil {
		t.Fatal(err)
	}
	opts, err := settings(f)
	if err != nil || !slices.Equal(opts.excludes, []string{"vendor"}) {
		t.Fatalf("%+v: %v", opts, err)
	}
	out, err := generate(fixture(), opts, f)
	if err != nil {
		t.Fatal(err)
	}
	contract := find(t, out, "contract", "msbuild_contract")
	if !slices.Equal(contract.AttrStrings("srcs"), []string{"App/Host.csproj", "App/Main.cs", "Custom.props", "Custom.tag", "Tests.csproj"}) {
		t.Fatal(contract.AttrStrings("srcs"))
	}
	find(t, out, "tests", "msbuild_graph_test")
	find(t, out, "host", "msbuild_graph_binary")
	if find(t, out, "publish_graph", "msbuild_graph").AttrString("target") != "Publish" {
		t.Fatal("missing Publish graph")
	}
	find(t, out, "host_publish", "msbuild_graph_layout")
}

func TestInvalidInputDoesNotEmitPartialRules(t *testing.T) {
	for _, tc := range []struct{ file, message string }{
		{"Missing.csproj", "missing"}, {"Tests.csproj", "cyclic"}, {"App/Host.csproj", "requires"},
	} {
		r := fixture()
		r.Directories["tests"][0].ProjectReferences = []string{tc.file}
		if tc.file == "App/Host.csproj" {
			r.Directories["App"][1].PublishAot = true
		}
		result, err := generate(r, options{}, nil)
		if err == nil || !strings.Contains(err.Error(), tc.message) || len(result.Gen)+len(result.Empty) > 0 {
			t.Errorf("%q: %v", tc.file, err)
		}
	}
}

func TestOnlyOwnedTargetsArePruned(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte(marker+"\nmsbuild_binary(name=\"gone\")\nmsbuild_library(name=\"manual\")\n"))
	if err != nil {
		t.Fatal(err)
	}
	out, err := generate(fixture(), options{}, f)
	if err != nil || len(out.Empty) != 1 || out.Empty[0].Name() != "gone" {
		t.Fatalf("unexpected cleanup %+v: %v", out.Empty, err)
	}
}

func TestReservedNames(t *testing.T) {
	for _, src := range []string{
		"filegroup(name=\"host_graph\")", "filegroup(name=\"host_graph_restore\")",
		"# keep\nfilegroup(name=\"host\")", "msbuild_library(name=\"host\")",
		"msbuild_graph(name=\"host_group\")",
	} {
		f, err := rule.LoadData("BUILD.bazel", "", []byte(src))
		if err != nil {
			t.Fatal(err)
		}
		if _, err := generate(fixture(), options{}, f); err == nil {
			t.Errorf("accepted %s", src)
		}
	}
	for _, name := range []string{"host_group", "host_graph", "host_graph_restore"} {
		if _, err := reconcile([]*rule.Rule{rule.NewRule("msbuild_binary", "host"), rule.NewRule("msbuild_library", name)}, nil, false); err == nil {
			t.Errorf("accepted %s", name)
		}
	}
}

func TestModeChangeWithKeptGroupSources(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte(marker+"\nmsbuild_binary(\n    name = \"host\",\n    srcs = [\"Main.cs\"],  # keep\n)\n"))
	if err != nil {
		t.Fatal(err)
	}
	if _, err := generate(fixture(), options{whole: true}, f); err == nil || f.Rules[0].Kind() != "msbuild_binary" {
		t.Fatal("switching to a graph launcher must not discard or forward a protected group source list")
	}
}

func TestWholeNativeAOT(t *testing.T) {
	r := fixture()
	r.Directories["App"][1].PublishAot = true
	out, err := generate(r, options{whole: true, publish: true}, nil)
	if err != nil {
		t.Fatal(err)
	}
	if !find(t, out, "contract", "msbuild_contract").AttrBool("full_sync") {
		t.Fatal("expected full Sync")
	}
	for _, name := range []string{"graph", "publish_graph"} {
		g := find(t, out, name, "msbuild_graph")
		if g.Attr("managed_sdk") == nil || g.AttrBool("managed_sdk") {
			t.Errorf("%s needs native inputs", name)
		}
	}
}

func TestConditionalGroupAndPublish(t *testing.T) {
	r := fixture()
	r.Directories["App"][1].RequiresFullSync = true
	out, err := generate(r, options{publish: true}, nil)
	if err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"contract", "publish_contract"} {
		if !find(t, out, name, "msbuild_contract").AttrBool("full_sync") {
			t.Errorf("%s needs full sync", name)
		}
	}
	if !slices.Equal(find(t, out, "publish_contract", "msbuild_contract").AttrStrings("projects"), []string{"App/Host.csproj"}) {
		t.Fatal("publish entry must be the application")
	}
}

func TestAddRunnerToExistingTest(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte(marker+"\nmsbuild_test(name=\"tests\", test_protocol=\"vstest\")\n"))
	if err != nil {
		t.Fatal(err)
	}
	if _, err := generate(fixture(), options{}, f); err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(f.Format()), "microsoft.testplatform.cli__18.13.0") {
		t.Fatalf("missing runner after regeneration: %s", f.Format())
	}
}

func TestRejectMissingRunner(t *testing.T) {
	r := fixture()
	r.Directories["tests"][0].TestRunner = nil
	if _, err := generate(r, options{}, nil); err == nil || !strings.Contains(err.Error(), "test_runner") {
		t.Fatalf("missing VSTest runner: %v", err)
	}
}

func TestCollectorUpdateAndKeep(t *testing.T) {
	for _, keep := range []bool{true, false} {
		src := marker + "\nmsbuild_test(\n    name=\"tests\",\n    test_coverage_collector={\"@nuget//:old\":\"old\"},"
		if keep {
			src += " # keep"
		}
		f, err := rule.LoadData("BUILD.bazel", "", []byte(src+"\n)\n"))
		if err != nil {
			t.Fatal(err)
		}
		r := fixture()
		r.Directories["tests"][0].TestCoverageCollector = "@nuget//:new"
		if _, err := generate(r, options{}, f); err != nil {
			t.Fatal(err)
		}
		if strings.Contains(string(f.Format()), "@nuget//:old") != keep {
			t.Errorf("unexpected collector after update: %s", f.Format())
		}
		if _, err := generate(fixture(), options{}, f); err != nil {
			t.Fatal(err)
		}
		if (f.Rules[0].Attr(collector) != nil) != keep {
			t.Error("unexpected collector after removal")
		}
	}
}

func TestProtectedElementsAndTestAttributes(t *testing.T) {
	for _, src := range []string{
		`msbuild_library(name = "gone", srcs = [
    "Manual.cs",  # keep
])`,
		`msbuild_test(name = "host", size = "small")`,
		`msbuild_test(name = "host", test_coverage_collector = {
    "@nuget//:custom": "dir",  # keep
})`,
	} {
		f, err := rule.LoadData("BUILD.bazel", "", []byte(marker+"\n"+src+"\n"))
		if err != nil {
			t.Fatal(err)
		}
		before := string(f.Format())
		if _, err := generate(fixture(), options{}, f); err == nil || string(f.Format()) != before {
			t.Errorf("unsafe rewrite of %s", src)
		}
	}
}

func TestLauncherOptionsOnLibraryConversion(t *testing.T) {
	for _, kind := range []string{"msbuild_library", "msbuild_graph_layout"} {
		f, err := rule.LoadData("BUILD.bazel", "", []byte(marker+"\nmsbuild_binary(name = \"app\", args = [\"--verbose\"])\n"))
		if err != nil {
			t.Fatal(err)
		}
		if _, err := reconcile([]*rule.Rule{rule.NewRule(kind, "app")}, f, false); err == nil || !strings.Contains(err.Error(), "args") {
			t.Fatalf("invalid conversion to %s: %v", kind, err)
		}
	}
}

func TestContractConfigurationAndPackageRepository(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte(`# gazelle:msbuild_package_lock @deps//:packages
# gazelle:msbuild_publish true
# Generated by rules_msbuild_gazelle
msbuild_contract(name = "contract", configuration = "Debug")
`))
	if err != nil {
		t.Fatal(err)
	}
	o, err := settings(f)
	if err != nil || o.configuration != "Debug" {
		t.Fatalf("configuration: %+v, %v", o, err)
	}
	r := fixture()
	r.Directories["App"][1].OutputPath = "App/bin/Debug/net11.0"
	r.Directories["tests"][0].TestCoverageCollector = "@nuget//:coverlet.collector__10.1.1"
	out, err := generate(r, o, f)
	if err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"contract", "publish_contract"} {
		if find(t, out, name, "msbuild_contract").AttrString("configuration") != "Debug" {
			t.Errorf("lost Debug on %s", name)
		}
	}
	if find(t, out, "host", "msbuild_binary").Attr("output_path") != nil {
		t.Fatal("unexpected Debug output override")
	}
	tests := find(t, out, "tests", "msbuild_test")
	tests.Insert(f)
	if !strings.Contains(string(f.Format()), "@deps//:coverlet.collector__10.1.1") ||
		!strings.Contains(string(f.Format()), "@deps//:microsoft.testplatform.cli__18.13.0") {
		t.Fatalf("wrong package repository: %s", f.Format())
	}
}

func TestProjectPackages(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte("# gazelle:msbuild_layout per_project\n# gazelle:msbuild_package_lock @deps//:packages\n"))
	if err != nil {
		t.Fatal(err)
	}
	o, err := settings(f)
	if err != nil || !o.perProject {
		t.Fatalf("settings: %+v, %v", o, err)
	}
	r := fixture()
	r.Directories["App"][1].RequiresFullSync = true
	w, err := planRules(r, o)
	if err != nil {
		t.Fatal(err)
	}
	root, err := w.emit("", f)
	if err != nil {
		t.Fatal(err)
	}
	if !slices.Equal(find(t, root, "tests", "msbuild_test").AttrStrings("deps"), []string{"//App:host"}) ||
		!slices.Equal(find(t, root, "contract", "msbuild_contract").AttrStrings("groups"), []string{":tests_group"}) {
		t.Fatal("expected only the root project on the root contract")
	}
	if got := string(f.Format()); !strings.Contains(got, "exports_files(") || strings.Count(got, "Custom.props") != 1 {
		t.Fatal(got)
	}
	sub, err := w.emit("App", nil)
	if err != nil {
		t.Fatal(err)
	}
	app := find(t, sub, "host", "msbuild_binary")
	if app.AttrString("project") != "Host.csproj" || !slices.Equal(app.AttrStrings("srcs"), []string{"Main.cs"}) ||
		!slices.Equal(app.AttrStrings("shared_srcs"), []string{"//:Custom.props", "//:Custom.tag"}) ||
		app.AttrString("output_path") != "out/app" || len(app.AttrStrings("visibility")) == 0 {
		t.Fatal("lost package-relative inputs, workspace-relative output or visibility")
	}
	c := find(t, sub, "host_contract", "msbuild_contract")
	if app.AttrString("contract") != ":host_contract" || c.AttrString("package_lock") != "@deps//:packages" || !c.AttrBool("full_sync") {
		t.Fatal("missing scoped contract settings")
	}
}

func TestIndependentProjectContracts(t *testing.T) {
	r := report{Directories: map[string][]project{
		"": {{Path: "Root.csproj", TargetFramework: "net11.0"}},
		"Lib": {
			{Path: "Lib/Base.csproj", TargetFramework: "net11.0"},
			{Path: "Lib/Independent.csproj", TargetFramework: "net11.0"},
		},
		"App": {{Path: "App/App.csproj", TargetFramework: "net11.0", HasPackages: true, RequiresFullSync: true,
			ProjectReferences: []string{"Lib/Base.csproj"}}},
		"Other": {{Path: "Other/Other.csproj", TargetFramework: "net11.0", ProjectReferences: []string{"Lib/Base.csproj"}}},
	}}
	for _, override := range []string{"", "@deps//:packages"} {
		w, err := planRules(r, options{perProject: true, lock: override})
		if err != nil {
			t.Fatal(err)
		}
		for _, tc := range []struct {
			pkg, name string
			fullSync  bool
		}{
			{"Lib", "base", false}, {"App", "app", true}, {"Other", "other", false},
		} {
			out, err := w.emit(tc.pkg, nil)
			if err != nil {
				t.Fatal(err)
			}
			c := find(t, out, tc.name+"_contract", "msbuild_contract")
			want := override
			if want == "" {
				want = "@nuget//:packages"
			}
			if c.AttrString("package_lock") != want || c.AttrBool("full_sync") != tc.fullSync {
				t.Errorf("incorrect settings on %s", tc.name)
			}
			if tc.pkg == "Lib" {
				independent := find(t, out, "independent_contract", "msbuild_contract")
				if find(t, out, "independent", "msbuild_library").AttrString("contract") != ":independent_contract" ||
					!slices.Equal(independent.AttrStrings("groups"), []string{":independent_group"}) ||
					independent.Attr("package_lock") != nil || independent.AttrBool("full_sync") {
					t.Error("independent project needs its own package-free contract")
				}
			}
		}
		out, err := w.emit("", nil)
		if err != nil {
			t.Fatal(err)
		}
		c := find(t, out, "contract", "msbuild_contract")
		if c.Attr("package_lock") != nil || c.AttrBool("full_sync") {
			t.Error("unrelated root contract received project settings")
		}
	}
}

func TestManagedProjectPackages(t *testing.T) {
	r := report{Directories: map[string][]project{
		"Lib": {{Path: "Lib/Core.fsproj", TargetFramework: "net11.0", OwnedSources: []string{"Lib/Core.fsi", "Lib/Core.fs"}, HasPackages: true, RequiresFullSync: true}},
		"App": {{Path: "App/Host.vbproj", TargetFrameworks: "net11.0", OutputType: "Exe", OwnedSources: []string{"App/Main.vb"},
			OutputPaths: map[string]string{"net11.0": "App/bin/Release/net11.0"}, ProjectReferences: []string{"Lib/Core.fsproj"}}},
		"Tests": {{Path: "Tests/Tests.csproj", TestProtocol: "executable", OutputType: "Exe", TargetFrameworks: "net11.0;net10.0",
			OutputPaths:  map[string]string{"net11.0": "Tests/bin/Release/net11.0", "net10.0": "Tests/bin/Release/net10.0"},
			OwnedSources: []string{"Tests/Program.cs", "Tests/Conditional.cs"}, ProjectReferences: []string{"App/Host.vbproj"}}},
	}}
	w, err := planRules(r, options{perProject: true, entry: "Tests/Tests.csproj"})
	if err != nil {
		t.Fatal(err)
	}
	for _, tc := range []struct {
		dir, name, kind, framework string
		frameworks, srcs, deps     []string
	}{
		{"Lib", "core", "msbuild_library", "net11.0", nil, []string{"Core.fsi", "Core.fs"}, nil},
		{"App", "host", "msbuild_binary", "", []string{"net11.0"}, []string{"Main.vb"}, []string{"//Lib:core"}},
		{"Tests", "tests", "msbuild_test", "", []string{"net11.0", "net10.0"}, []string{"Program.cs", "Conditional.cs"}, []string{"//App:host"}},
	} {
		result, err := w.emit(tc.dir, nil)
		if err != nil {
			t.Fatal(err)
		}
		out := find(t, result, tc.name, tc.kind)
		if !slices.Equal(out.AttrStrings("srcs"), tc.srcs) || !slices.Equal(out.AttrStrings("deps"), tc.deps) ||
			!slices.Equal(out.AttrStrings("frameworks"), tc.frameworks) || out.AttrString("framework") != tc.framework {
			t.Errorf("incorrect project inputs or frameworks for %s", tc.name)
		}
		c := find(t, result, tc.name+"_contract", "msbuild_contract")
		if c.AttrString("package_lock") != "@nuget//:packages" || !c.AttrBool("full_sync") {
			t.Errorf("missing transitive lock or full sync on %s", tc.name)
		}
	}
}

func TestMixedCaseProjectExtensions(t *testing.T) {
	for _, ext := range []string{".CsProj", ".FSPROJ", ".VbProj"} {
		p := project{Path: "Tests" + ext, TargetFramework: "net11.0", TestProtocol: "vstest", TestRunner: map[string]string{"@nuget//:microsoft.testplatform.cli__18.13.0": "contentFiles/any/net10.0/vstest.console.dll"}, HasPackages: true}
		r := report{Directories: map[string][]project{"": {p}}}
		out, err := generate(r, options{perProject: ext != ".CsProj", lock: "@deps//:packages"}, nil)
		if err != nil {
			t.Fatal(err)
		}
		if got := find(t, out, "tests", "msbuild_test").AttrString("project"); got != p.Path {
			t.Errorf("changed project spelling from %q to %q", p.Path, got)
		}
		if got := find(t, out, "contract", "msbuild_contract").AttrString("package_lock"); got != "@deps//:packages" {
			t.Errorf("unexpected lock %q", got)
		}
	}
}

func TestMultiTargetOutputValidation(t *testing.T) {
	p := project{Path: "Lib.csproj", TargetFrameworks: "net10.0;net11.0", OutputPaths: map[string]string{"net10.0": "bin/Release/net10.0"}}
	r := report{Directories: map[string][]project{"": {p}}}
	for _, tc := range []struct {
		options         options
		output, message string
	}{
		{options{}, "bin/Release/net11.0", "per_project"},
		{options{whole: true}, "bin/Release/net11.0", "per_project"},
		{options{perProject: true}, "", "missing inspected output"},
		{options{perProject: true}, "custom/net11.0", "custom output path"},
	} {
		p.OutputPaths["net11.0"] = tc.output
		if w, err := planRules(r, tc.options); w != nil || err == nil || !strings.Contains(err.Error(), tc.message) {
			t.Errorf("expected %q, got %v", tc.message, err)
		}
	}
}

func TestUpdateFrameworkOrder(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte(marker+"\n"+`msbuild_test(
    name = "tests",
    frameworks = ["net10.0", "net11.0"],
)`))
	if err != nil {
		t.Fatal(err)
	}
	next := rule.NewRule("msbuild_test", "tests")
	want := []string{"net11.0", "net10.0"}
	next.SetAttr("frameworks", want)
	if _, err := reconcile([]*rule.Rule{next}, f, true); err != nil || !slices.Equal(f.Rules[0].AttrStrings("frameworks"), want) {
		t.Fatalf("updated framework order: %v, %v", f.Rules[0].AttrStrings("frameworks"), err)
	}
}

func TestProtectedFrameworkSettings(t *testing.T) {
	for _, tc := range []struct {
		attr         string
		multi, valid bool
	}{
		{`framework = "net10.0"`, true, true},
		{`framework = "net9.0"`, true, false},
		{`output_path = "custom"`, true, false},
		{`frameworks = ["net10.0", "net11.0"]`, false, false},
	} {
		f, err := rule.LoadData("BUILD.bazel", "", []byte(marker+"\nmsbuild_test(\n    name = \"tests\",\n    "+tc.attr+",  # keep\n)"))
		if err != nil {
			t.Fatal(err)
		}
		next := rule.NewRule("msbuild_test", "tests")
		if tc.multi {
			next.SetAttr("frameworks", []string{"net11.0", "net10.0"})
		} else {
			next.SetAttr("framework", "net11.0")
		}
		if _, err := reconcile([]*rule.Rule{next}, f, true); (err == nil) != tc.valid {
			t.Errorf("unexpected result for %s: %v", tc.attr, err)
		}
	}
}

func TestPackageBoundaries(t *testing.T) {
	r := report{Directories: map[string][]project{"src": {
		{Path: "src/A/Core.csproj", TargetFramework: "net11.0", OwnedSources: []string{"src/A/sub/One.cs"}, SharedSources: []string{"src/Directory.Build.props", "global.json"}},
		{Path: "src/B/Core.csproj", TargetFramework: "net11.0", ProjectReferences: []string{"src/A/Core.csproj"}, SharedSources: []string{"src/Directory.Build.props", "global.json"}},
		{Path: "src/B/Other.csproj", TargetFramework: "net11.0", ProjectReferences: []string{"src/B/Core.csproj"}},
	}}}
	if _, err := planRules(r, options{}); err == nil {
		t.Fatal("root layout accepted duplicate names")
	}
	if _, err := planRules(r, options{perProject: true, configuration: "Debug"}); err == nil {
		t.Fatal("discarded non-default root contract configuration")
	}
	w, err := planRules(r, options{perProject: true, configuration: "Release"})
	if err != nil {
		t.Fatal(err)
	}
	a, err := w.emit("src/A", nil)
	if err != nil || len(a.Gen) != 2 || !slices.Equal(find(t, a, "core", "msbuild_library").AttrStrings("srcs"), []string{"sub/One.cs"}) {
		t.Fatalf("local subdirectory: %v", err)
	}
	b, err := w.emit("src/B", nil)
	if err != nil || !slices.Equal(find(t, b, "core", "msbuild_library").AttrStrings("deps"), []string{"//src/A:core"}) ||
		!slices.Equal(find(t, b, "other", "msbuild_library").AttrStrings("deps"), []string{":core"}) {
		t.Fatalf("cross-package or local dependency: %v", err)
	}
	for pkg, name := range map[string]string{"": "global.json", "src": "Directory.Build.props"} {
		out, err := w.emit(pkg, nil)
		if err != nil || len(out.Gen) != 1 {
			t.Fatalf("expected one export in %q: %v", pkg, err)
		}
		f := rule.EmptyFile("BUILD.bazel", pkg)
		find(t, out, "", "exports_files").Insert(f)
		if got := string(f.Format()); strings.Count(got, name) != 1 {
			t.Fatal(got)
		}
	}
	f, err := rule.LoadData("BUILD.bazel", "src/B", []byte("filegroup(name = \"core_contract\")"))
	if err != nil {
		t.Fatal(err)
	}
	if _, err := w.emit("src/B", f); err == nil {
		t.Fatal("accepted collision with generated contract")
	}
}

func TestMergeExports(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte(`exports_files(["manual"])
# keep
# Generated by rules_msbuild_gazelle
exports_files(["fixed"])

# Generated by rules_msbuild_gazelle
exports_files(["restricted", "extra"], visibility = ["//app:__pkg__"])

# Generated by rules_msbuild_gazelle
exports_files([
    "obsolete",
    "custom",  # keep
])
`))
	if err != nil {
		t.Fatal(err)
	}
	for range 2 {
		if err := mergeExports(&language.GenerateResult{}, f, []string{"manual", "fixed", "restricted", "new", "new"}, nil); err != nil {
			t.Fatal(err)
		}
		got := string(f.Format())
		for _, want := range []string{"manual", "fixed", "custom", "restricted", "extra", "//app:__pkg__", "new"} {
			if strings.Count(got, want) != 1 || strings.Contains(got, "obsolete") {
				t.Fatal(got)
			}
		}
	}
}

func TestInvalidLayout(t *testing.T) {
	for _, value := range []string{"other", "per_project\n# gazelle:msbuild_mode whole", "per_project\n# gazelle:msbuild_publish true"} {
		f, err := rule.LoadData("BUILD.bazel", "", []byte("# gazelle:msbuild_layout "+value+"\n"))
		if err != nil {
			t.Fatal(err)
		}
		if _, err := settings(f); err == nil {
			t.Errorf("accepted layout %q", value)
		}
	}
}

func TestExistingPackageAndRootLock(t *testing.T) {
	f, err := rule.LoadData("BUILD.bazel", "", []byte("# gazelle:msbuild_layout per_project\n# gazelle:msbuild_package_lock :packages\n"))
	if err != nil {
		t.Fatal(err)
	}
	o, err := settings(f)
	if err != nil || o.lock != "//:packages" {
		t.Fatalf("relative lock: %+v, %v", o, err)
	}
	o.buildFile = func(dir string) (*rule.File, error) {
		if dir == "App/Extra" {
			return rule.EmptyFile("BUILD.bazel", dir), nil
		}
		return nil, nil
	}
	r := fixture()
	r.Directories["App"][1].OwnedSources = []string{"App/Host.csproj", "App/Extra/sub/File.cs"}
	w, err := planRules(r, o)
	if err != nil || !slices.Equal(w.exports["App/Extra"], []string{"sub/File.cs"}) {
		t.Fatalf("nested package: %v, %v", w, err)
	}
	o.perProject = false
	if _, err := planRules(r, o); err == nil || !strings.Contains(err.Error(), "App/Extra") {
		t.Fatal("root layout accepted a nested BUILD file")
	}
}

func TestKeptContractTransitions(t *testing.T) {
	for _, tc := range []struct {
		old      string
		explicit bool
	}{
		{"# keep\nmsbuild_binary(name = \"app\")", true},
		{"msbuild_binary(\n    name = \"app\",\n    contract = \":app_contract\",  # keep\n)", false},
	} {
		f, err := rule.LoadData("BUILD.bazel", "App", []byte(marker+"\n"+tc.old+"\n"))
		if err != nil {
			t.Fatal(err)
		}
		next := rule.NewRule("msbuild_binary", "app")
		if tc.explicit {
			next.SetAttr("contract", ":app_contract")
		}
		if _, err := reconcile([]*rule.Rule{next}, f, true); err == nil {
			t.Errorf("accepted protected contract change for %s", tc.old)
		}
	}
}

func TestKeptCustomContract(t *testing.T) {
	for _, keepRule := range []bool{false, true} {
		for _, fullSync := range []bool{false, true} {
			before, after := "", "  # keep"
			if keepRule {
				before, after = "# keep\n", ""
			}
			f, err := rule.LoadData("BUILD.bazel", "App", []byte(marker+"\n"+before+`msbuild_binary(
    name = "host",
    contract = ":custom",`+after+`
    shared_srcs = [
        "//:Old.props",  # keep
    ],
)
msbuild_contract(name = "custom", groups = [":host_group"])
`))
			if err != nil {
				t.Fatal(err)
			}
			r := fixture()
			r.Directories["App"][1].RequiresFullSync = fullSync
			w, err := planRules(r, options{perProject: true, entry: "App/Host.csproj", buildFile: func(dir string) (*rule.File, error) {
				if dir == "App" {
					return f, nil
				}
				return nil, nil
			}})
			if err != nil {
				t.Fatal(err)
			}
			out, err := w.emit("App", f)
			if err != nil || len(out.Gen) != 1 || out.Gen[0].AttrString("contract") != ":custom" {
				t.Fatalf("kept custom contract, keepRule=%t fullSync=%t: %+v %v", keepRule, fullSync, out, err)
			}
			root, err := rule.LoadData("BUILD.bazel", "", []byte(marker+"\n"+`exports_files(["Old.props","Gone.props"])`))
			if err != nil {
				t.Fatal(err)
			}
			if _, err := w.emit("", root); err != nil {
				t.Fatal(err)
			}
			if got := string(root.Format()); !strings.Contains(got, "Old.props") || strings.Contains(got, "Gone.props") {
				t.Fatal(got)
			}
		}
	}
}

func TestHandwrittenAncestorExport(t *testing.T) {
	for _, pkg := range []string{"", "eng"} {
		file := "eng/props/Common.props"
		name := relative(pkg, file)
		f, err := rule.LoadData("BUILD.bazel", pkg, []byte(`exports_files(srcs = ["`+name+`"], visibility = ["//:__subpackages__"])`))
		if err != nil {
			t.Fatal(err)
		}
		r := fixture()
		r.Directories["App"][1].SharedSources = []string{file}
		w, err := planRules(r, options{perProject: true, entry: "App/Host.csproj", buildFile: func(dir string) (*rule.File, error) {
			if dir == pkg {
				return f, nil
			}
			return nil, nil
		}})
		if err != nil {
			t.Fatal(err)
		}
		if w.owner(file) != pkg {
			t.Fatalf("%s moved to //%s", file, w.owner(file))
		}
		if _, err := w.emit(pkg, f); err != nil {
			t.Fatal(err)
		}
		if got := string(f.Format()); strings.Count(got, "exports_files(") != 1 || !strings.Contains(got, name) {
			t.Fatal(got)
		}
	}
	f, err := rule.LoadData("BUILD.bazel", "", []byte(`exports_files(glob(["*.json"]))`))
	if err != nil {
		t.Fatal(err)
	}
	if err := mergeExports(&language.GenerateResult{}, f, []string{"global.json"}, nil); err == nil {
		t.Fatal("cannot safely add a second export alongside a dynamic expression")
	}
}

func TestKeptScopedContract(t *testing.T) {
	for _, label := range []string{":host_contract", "host_contract", "//App:host_contract"} {
		t.Run(label, func(t *testing.T) { checkKeptContract(t, label) })
	}
}

func checkKeptContract(t *testing.T, label string) {
	f, err := rule.LoadData("BUILD.bazel", "App", []byte(marker+`
msbuild_contract(name = "host_contract", groups = [":host_group"])

# Generated by rules_msbuild_gazelle
# keep
msbuild_binary(
    name = "host",
    contract = "`+label+`",
    shared_srcs = ["//:Custom.props"],
)
`))
	if err != nil {
		t.Fatal(err)
	}
	next := rule.NewRule("msbuild_binary", "host")
	next.SetAttr("contract", ":host_contract")
	if _, err := reconcile([]*rule.Rule{next, rule.NewRule("msbuild_contract", "host_contract")}, f, true); err != nil {
		t.Fatal(err)
	}
	w, err := planRules(fixture(), options{perProject: true, entry: "unused/Excluded.csproj", buildFile: func(dir string) (*rule.File, error) {
		if dir == "App" {
			return f, nil
		}
		return nil, nil
	}})
	if err != nil {
		t.Fatal(err)
	}
	out, err := w.emit("App", f)
	if err != nil || len(out.Gen) != 0 || len(out.Empty) != 0 || !w.keptSources["//:Custom.props"] {
		t.Fatalf("expected kept app to retain its contract and export: %+v, %v", out, err)
	}
}
