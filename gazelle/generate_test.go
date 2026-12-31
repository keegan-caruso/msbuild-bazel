package msbuild

import (
	"slices"
	"strings"
	"testing"

	"github.com/bazel-contrib/bazel-gazelle/v2/language"
	"github.com/bazel-contrib/bazel-gazelle/v2/rule"
)

func fixture() report {
	return report{Directories: map[string][]project{
		"": {{Path: "dirs.proj", IsTraversal: true, ProjectReferences: []string{"App/dirs.proj", "Tests.csproj"}}},
		"App": {
			{Path: "App/dirs.proj", IsTraversal: true, ProjectReferences: []string{"App/Host.csproj"}},
			{Path: "App/Host.csproj", TargetFramework: "net11.0", OutputType: "WinExe", AssemblyName: "Tool", OutputPath: "out/app", OwnedSources: []string{"App/Host.csproj", "App/Main.cs"}, SharedSources: []string{"Custom.props", "Custom.tag"}},
		},
		"unused": {{Path: "unused/Excluded.csproj", TargetFramework: "net11.0"}},
		"tests":  {{Path: "Tests.csproj", TestProtocol: "vstest", OutputType: "Library", HasPackages: true, TargetFramework: "net11.0", OwnedSources: []string{"Tests.csproj"}, SharedSources: []string{"Custom.props"}, ProjectReferences: []string{"App/Host.csproj"}}},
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
		if _, err := reconcile([]*rule.Rule{rule.NewRule("msbuild_binary", "host"), rule.NewRule("msbuild_library", name)}, nil); err == nil {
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
		if _, err := reconcile([]*rule.Rule{rule.NewRule(kind, "app")}, f); err == nil || !strings.Contains(err.Error(), "args") {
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
	if !strings.Contains(string(f.Format()), "@deps//:coverlet.collector__10.1.1") {
		t.Fatalf("wrong package repository: %s", f.Format())
	}
}
