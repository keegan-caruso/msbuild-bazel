package msbuild

import (
	"cmp"
	"fmt"
	"maps"
	"path"
	"regexp"
	"slices"
	"strings"

	"github.com/bazel-contrib/bazel-gazelle/v2/rule"
)

type report struct {
	Directories map[string][]project
	Diagnostics []struct{ Path, Code, Message string }
}

type project struct {
	Path, TargetFramework, TargetFrameworks, OutputType, AssemblyName, OutputPath string
	OutputPaths, TestRunner                                                       map[string]string
	TestProtocol, TestCoverage, TestCoverageCollector                             string
	IsTraversal, PublishAot, HasPackages, RequiresFullSync, RequiresWholeGraph    bool
	ProjectReferences, OwnedSources, SharedSources                                []string
}

// Follow evaluated edges, including Traversal's conditional globs and exclusions.
// A root dirs.proj defines the workspace selection unless overridden.
func (r report) selectProjects(entry string) ([]project, error) {
	all := map[string]project{}
	for _, dir := range r.Directories {
		for _, p := range dir {
			all[p.Path] = p
		}
	}
	if entry == "" && all["dirs.proj"].IsTraversal {
		entry = "dirs.proj"
	}
	roots := slices.Sorted(maps.Keys(all))
	if entry != "" {
		roots = []string{entry}
	}
	active, seen := map[string]bool{}, map[string]bool{}
	var projects []project
	var visit func(string) error
	visit = func(file string) error {
		if active[file] {
			return fmt.Errorf("cyclic project reference at %s", file)
		}
		if seen[file] {
			return nil
		}
		p, ok := all[file]
		if !ok {
			return fmt.Errorf("project missing from inspection: %s", file)
		}
		active[file] = true
		for _, ref := range p.ProjectReferences {
			if !p.IsTraversal && all[ref].IsTraversal {
				return fmt.Errorf("%s references Traversal project %s directly", file, ref)
			}
			if err := visit(ref); err != nil {
				return err
			}
		}
		delete(active, file)
		seen[file] = true
		if !p.IsTraversal {
			projects = append(projects, p)
		}
		return nil
	}
	for _, file := range roots {
		if err := visit(file); err != nil {
			return nil, err
		}
	}
	return projects, nil
}

var punctuation = regexp.MustCompile("[^a-z0-9_]+")

func target(file string) string {
	return strings.Trim(punctuation.ReplaceAllString(strings.ToLower(strings.TrimSuffix(path.Base(file), path.Ext(file))), "_"), "_")
}

// Projects in the root package share a single contract.
func (w *workspace) scope(file string) string {
	if w.pkg(file) == "" {
		return ""
	}
	return file
}

// Group builds require identical locks on both ends of every reference.
// Walk in both directions so unrelated projects need no inventory.
func (w *workspace) packageLocks(projects []project, override string) map[string]string {
	locks := map[string]string{}
	if !w.perProject && override != "" {
		locks[""] = override
		return locks
	}
	adjacent := map[string][]string{}
	var pending []string
	for _, p := range projects {
		scope := w.scope(p.Path)
		if p.HasPackages {
			pending = append(pending, scope)
		}
		for _, ref := range p.ProjectReferences {
			dep := w.scope(ref)
			adjacent[scope] = append(adjacent[scope], dep)
			adjacent[dep] = append(adjacent[dep], scope)
		}
	}
	for len(pending) > 0 {
		file := pending[0]
		pending = pending[1:]
		if locks[file] == "" {
			locks[file] = cmp.Or(override, "@nuget//:packages")
			pending = append(pending, adjacent[file]...)
		}
	}
	return locks
}

func planRules(r report, o options) (*workspace, error) {
	if len(r.Diagnostics) > 0 {
		var messages []string
		for _, d := range r.Diagnostics {
			messages = append(messages, fmt.Sprintf("%s [%s] %s", d.Path, d.Code, d.Message))
		}
		return nil, fmt.Errorf("ProjectSync inspection failed:\n%s", strings.Join(messages, "\n"))
	}
	projects, err := r.selectProjects(o.entry)
	if err != nil {
		return nil, err
	}
	if len(projects) == 0 {
		return nil, fmt.Errorf("no buildable projects selected")
	}
	w, err := r.newWorkspace(projects, o)
	if err != nil {
		return nil, err
	}
	names := map[string]string{}
	referenced := map[string]bool{}
	locks := w.packageLocks(projects, o.lock)
	fullSync := map[string]bool{}
	var nativeAOT bool
	var groups, entries, files, apps []string
	for _, p := range projects {
		name := target(p.Path)
		pkg := w.pkg(p.Path)
		key := pkg + ":" + name
		if name == "" || names[key] != "" {
			return nil, fmt.Errorf("ambiguous target %q for %s and %s", name, names[key], p.Path)
		}
		names[key] = p.Path
		nativeAOT = nativeAOT || p.PublishAot
		// selectProjects visits dependencies before their consumers.
		fullSync[p.Path] = p.RequiresFullSync || p.PublishAot
		for _, ref := range p.ProjectReferences {
			fullSync[p.Path] = fullSync[p.Path] || fullSync[ref]
		}
		if p.TargetFrameworks != "" && !o.perProject {
			return nil, fmt.Errorf("%s: multiple target frameworks require # gazelle:msbuild_layout per_project", p.Path)
		}
		ext := strings.ToLower(path.Ext(p.Path))
		groupable := ext == ".csproj" || o.perProject && (ext == ".fsproj" || ext == ".vbproj")
		if !o.whole && (p.RequiresWholeGraph || p.PublishAot || p.TargetFramework == "" && p.TargetFrameworks == "" || !groupable) {
			return nil, fmt.Errorf("%s requires # gazelle:msbuild_mode whole in the root layout", p.Path)
		}
		if pkg == "" {
			fullSync[""] = fullSync[""] || fullSync[p.Path]
			groups = append(groups, ":"+name+"_group")
		}
		if o.perProject {
			for _, ref := range p.ProjectReferences {
				if w.pkg(ref) != pkg {
					referenced[ref] = true
				}
			}
			continue
		}
		entries = append(entries, p.Path)
		if p.kind() == "binary" {
			apps = append(apps, p.Path)
		}
		files = append(files, p.OwnedSources...)
		files = append(files, p.SharedSources...)
	}

	// Configuration is read back from the root contract on every run.
	// Without a root project, only the default survives regeneration.
	if len(groups) == 0 {
		if o.configuration != "" && o.configuration != "Release" {
			return nil, fmt.Errorf("per_project has no root project to retain contract configuration %q", o.configuration)
		}
		o.configuration = ""
	}
	slices.Sort(files)
	files = slices.Compact(files)
	configuration := o.configuration
	if configuration == "" {
		configuration = "Release"
	}
	newContract := func(name, scope string) *rule.Rule {
		c := rule.NewRule("msbuild_contract", name)
		if o.configuration != "" {
			c.SetAttr("configuration", o.configuration)
		}
		if locks[scope] != "" {
			c.SetAttr("package_lock", locks[scope])
		}
		if fullSync[scope] {
			c.SetAttr("full_sync", true)
		}
		return c
	}
	newGraph := func(name string, contract *rule.Rule) *rule.Rule {
		g := rule.NewRule("msbuild_graph", name)
		g.SetAttr("contract", ":"+contract.Name())
		if nativeAOT {
			g.SetAttr("managed_sdk", false)
		}
		return g
	}
	contract := newContract("contract", "")
	var gen []*rule.Rule
	if len(groups) > 0 {
		gen = append(gen, contract)
	}
	if o.whole {
		contract.SetAttr("projects", entries)
		contract.SetAttr("srcs", files)
		gen = append(gen, newGraph("graph", contract))
	} else {
		contract.SetAttr("groups", groups)
	}
	if o.publish && len(apps) > 0 {
		// Only ordinary contracts carry evaluated PublishOutputs. Keep the
		// extra evaluation off the Build path and share it between apps.
		publishContract := contract
		if !o.whole {
			publishContract = newContract("publish_contract", "")
			publishContract.SetAttr("projects", apps)
			publishContract.SetAttr("srcs", files)
			gen = append(gen, publishContract)
		}
		publish := newGraph("publish_graph", publishContract)
		publish.SetAttr("target", "Publish")
		gen = append(gen, publish)
	}
	w.rules[""] = gen
	for _, p := range projects {
		pkg := w.pkg(p.Path)
		name := target(p.Path)
		scope := w.scope(p.Path)
		kind := p.kind()
		var out *rule.Rule
		if o.whole {
			suffix := kind
			if kind == "library" {
				suffix = "layout"
			}
			out = rule.NewRule("msbuild_graph_"+suffix, name)
			out.SetAttr("graph", ":graph")
		} else {
			out = rule.NewRule("msbuild_"+kind, name)
			if err := p.setFrameworks(out, configuration); err != nil {
				return nil, err
			}
			if referenced[p.Path] {
				out.SetAttr("visibility", []string{"//:__subpackages__"})
			}
			if custom := w.contracts[pkg+":"+name]; custom != "" {
				out.SetAttr("contract", custom)
			} else if pkg != "" && (fullSync[scope] || locks[scope] != "" || o.configuration != "") {
				c := newContract(name+"_contract", scope)
				c.SetAttr("groups", []string{":" + name + "_group"})
				out.SetAttr("contract", ":"+c.Name())
				w.rules[pkg] = append(w.rules[pkg], c)
			}
			w.setInputs(out, pkg, p)
			if p.OutputType == "WinExe" || (p.TestProtocol == "vstest" && p.OutputType == "Exe") {
				out.SetAttr("output_type", p.OutputType)
			}
			if p.AssemblyName != "" && p.AssemblyName != strings.TrimSuffix(path.Base(p.Path), path.Ext(p.Path)) {
				out.SetAttr("assembly_name", p.AssemblyName)
			}
		}
		out.SetAttr("project", relative(pkg, p.Path))
		if p.TestProtocol != "" && p.TestProtocol != "executable" {
			out.SetAttr("test_protocol", p.TestProtocol)
		}
		if p.TestProtocol == "vstest" {
			repo, _, ok := strings.Cut(locks[scope], ":")
			if !ok || len(p.TestRunner) != 1 {
				return nil, fmt.Errorf("%s: VSTest requires one locked test_runner and an explicit package lock target", p.Path)
			}
			for label, dll := range p.TestRunner {
				out.SetAttr(runner, map[string]string{repo + ":" + strings.TrimPrefix(label, "@nuget//:"): dll})
			}
		}
		if p.TestCoverage != "" {
			out.SetAttr("test_coverage", p.TestCoverage)
		}
		if p.TestCoverageCollector != "" {
			pkg, _, ok := strings.Cut(locks[scope], ":")
			if !ok {
				return nil, fmt.Errorf("coverage requires a package lock label with an explicit target")
			}
			label := pkg + ":" + strings.TrimPrefix(p.TestCoverageCollector, "@nuget//:")
			out.SetAttr("test_coverage_collector", map[string]string{label: "build/netstandard2.0"})
		}
		w.rules[pkg] = append(w.rules[pkg], out)
		if o.publish && kind == "binary" {
			layout := rule.NewRule("msbuild_graph_layout", name+"_publish")
			layout.SetAttr("graph", ":publish_graph")
			layout.SetAttr("project", p.Path)
			w.rules[pkg] = append(w.rules[pkg], layout)
		}
	}
	return w, nil
}

func (p project) setFrameworks(out *rule.Rule, configuration string) error {
	base := path.Join(path.Dir(p.Path), "bin", configuration)
	if p.TargetFrameworks == "" {
		out.SetAttr("framework", p.TargetFramework)
		if p.OutputPath != "" && p.OutputPath != path.Join(base, p.TargetFramework) {
			out.SetAttr("output_path", p.OutputPath)
		}
		return nil
	}
	// TargetFrameworks also creates an outer build when it has one entry.
	// The first inner build is the default for running binaries and tests.
	frameworks := strings.Split(p.TargetFrameworks, ";")
	for _, tfm := range frameworks {
		dir := p.OutputPaths[tfm]
		if dir == "" {
			return fmt.Errorf("%s: missing inspected output for framework %q", p.Path, tfm)
		}
		if dir != path.Join(base, tfm) {
			return fmt.Errorf("%s: custom output path %q for %s is unsupported with TargetFrameworks", p.Path, dir, tfm)
		}
	}
	out.SetAttr("frameworks", frameworks)
	return nil
}

func (p project) kind() string {
	if p.TestProtocol != "" {
		return "test"
	}
	if p.OutputType == "Exe" || p.OutputType == "WinExe" {
		return "binary"
	}
	return "library"
}
