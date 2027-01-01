package msbuild

import (
	"fmt"
	"path"
	"slices"
	"strings"

	"github.com/bazel-contrib/bazel-gazelle/v2/language"
	"github.com/bazel-contrib/bazel-gazelle/v2/rule"
	bzl "github.com/bazelbuild/buildtools/build"
)

// A workspace is planned before emission so package boundaries and references
// are independent of the order in which Gazelle visits directories.
type workspace struct {
	perProject  bool
	rules       map[string][]*rule.Rule
	exports     map[string][]string
	keptSources map[string]bool
	contracts   map[string]string
}

func (w *workspace) pkg(file string) string {
	if !w.perProject {
		return ""
	}
	return directory(file)
}

func directory(file string) string {
	dir, _ := path.Split(file)
	return strings.TrimSuffix(dir, "/")
}

func relative(pkg, file string) string {
	return strings.TrimPrefix(file, pkg+"/")
}

func packageLabel(from, to, name string) string {
	if from == to {
		return ":" + name
	}
	return "//" + to + ":" + name
}

func (r report) newWorkspace(projects []project, o options) (*workspace, error) {
	w := &workspace{
		perProject: o.perProject, rules: map[string][]*rule.Rule{}, exports: map[string][]string{},
		keptSources: map[string]bool{}, contracts: map[string]string{},
	}
	// Record existing packages before adding any new shared-file packages.
	// In particular, eng/BUILD may already export props/Common.props.
	seen := map[string]bool{}
	var shared []string
	rootOwnsInputs := false
	for _, p := range projects {
		pkg := w.pkg(p.Path)
		w.rules[pkg] = nil
		for _, file := range slices.Concat([]string{p.Path}, p.OwnedSources, p.SharedSources) {
			if pkg != "" && !strings.HasPrefix(file, pkg+"/") {
				shared = append(shared, file)
			}
			for dir := directory(file); !seen[dir] && o.buildFile != nil; dir = directory(dir) {
				seen[dir] = true
				f, err := o.buildFile(dir)
				if err != nil {
					return nil, err
				}
				if f == nil {
					continue
				}
				if !o.perProject && dir != "" {
					return nil, fmt.Errorf("%s crosses package //%s; use # gazelle:msbuild_layout per_project or move the nested BUILD file", file, dir)
				}
				w.rules[dir] = nil
				for _, r := range f.Rules {
					if dir == "" && !slices.Contains(r.Comments(), marker) && r.Kind() != "msbuild_gazelle" && r.Kind() != "msbuild_nuget_package" {
						rootOwnsInputs = true
					}
					w.recordKept(dir, r)
				}
			}
		}
	}
	// Whole-rule keeps survive a narrower entry selection. Their labels
	// still need exports, but they must not create new package boundaries.
	if o.perProject && o.buildFile != nil {
		for dir := range r.Directories {
			if seen[dir] {
				continue
			}
			f, err := o.buildFile(dir)
			if err != nil {
				return nil, err
			}
			if f != nil {
				for _, old := range f.Rules {
					if old.ShouldKeep() {
						w.recordKept(dir, old)
					}
				}
			}
		}
	}
	// A root with handwritten rules can refer to any of its descendants,
	// including through globs. Keep its existing package boundaries intact.
	if !rootOwnsInputs {
		slices.Sort(shared)
		for _, file := range slices.Compact(shared) {
			if w.owner(file) == "" {
				w.rules[directory(file)] = nil
			}
		}
	}
	return w, nil
}

func (w *workspace) recordKept(pkg string, r *rule.Rule) {
	switch r.Kind() {
	case "msbuild_library", "msbuild_binary", "msbuild_test":
	default:
		return
	}
	if c := r.AttrString("contract"); pkg != "" && c != "" && (r.ShouldKeep() || kept(r, "contract")) {
		if !scopedContract(pkg, r) {
			w.contracts[pkg+":"+r.Name()] = c
		}
	}
	for _, key := range []string{"srcs", "shared_srcs"} {
		list, ok := r.Attr(key).(*bzl.ListExpr)
		if !ok {
			continue
		}
		all := r.ShouldKeep() || rule.ShouldKeep(list) || rule.ShouldKeep(&bzl.AssignExpr{Comments: *r.AttrComments(key)})
		for _, item := range list.List {
			if s, ok := item.(*bzl.StringExpr); ok && (all || rule.ShouldKeep(item)) {
				w.keptSources[s.Value] = true
			}
		}
	}
}

func (w *workspace) owner(file string) string {
	for dir := w.pkg(file); dir != ""; dir = directory(dir) {
		if _, ok := w.rules[dir]; ok {
			return dir
		}
	}
	return ""
}

func (w *workspace) source(pkg, file string) string {
	owner := w.owner(file)
	name := relative(owner, file)
	if owner == pkg {
		return name
	}
	w.exports[owner] = append(w.exports[owner], name)
	return packageLabel(pkg, owner, name)
}

func (w *workspace) setInputs(out *rule.Rule, pkg string, p project) {
	setSources := func(attr string, files []string) {
		var labels []string
		for _, file := range files {
			if file != p.Path {
				labels = append(labels, w.source(pkg, file))
			}
		}
		if len(labels) > 0 {
			out.SetAttr(attr, labels)
		}
	}
	setSources("srcs", p.OwnedSources)
	setSources("shared_srcs", p.SharedSources)
	var deps []string
	for _, ref := range p.ProjectReferences {
		deps = append(deps, packageLabel(pkg, w.pkg(ref), target(ref)))
	}
	if len(deps) > 0 {
		out.SetAttr("deps", deps)
	}
}

func (w *workspace) emit(pkg string, f *rule.File) (language.GenerateResult, error) {
	if !w.perProject && pkg != "" {
		return language.GenerateResult{}, nil
	}
	result, err := reconcile(w.rules[pkg], f, pkg != "")
	if err != nil {
		return result, err
	}
	if w.perProject && (f != nil || len(w.exports[pkg]) > 0) {
		err = mergeExports(&result, f, w.exports[pkg], w.keptSources)
	}
	return result, err
}

// exports_files has no name and uses a positional list. Gazelle's normal
// named-attribute merger cannot distinguish it from a handwritten export.
func mergeExports(result *language.GenerateResult, f *rule.File, files []string, keptSources map[string]bool) error {
	var generated *rule.Rule
	manual := map[string]bool{}
	dynamic := false
	if f != nil {
		for _, r := range f.Rules {
			if r.Kind() != "exports_files" {
				continue
			}
			arg := r.Attr("srcs")
			if len(r.Args()) > 0 {
				arg = r.Args()[0]
			}
			list, ok := arg.(*bzl.ListExpr)
			if !ok {
				dynamic = true
				continue
			}
			// Treat user-specified visibility and licenses as handwritten exports.
			if len(r.Args()) == 1 && len(r.AttrKeys()) == 0 && slices.Contains(r.Comments(), marker) && !r.ShouldKeep() && !rule.ShouldKeep(list) {
				if generated != nil {
					return fmt.Errorf("multiple generated exports_files in %s", f.Path)
				}
				generated = r
				for _, elem := range list.List {
					if s, ok := elem.(*bzl.StringExpr); ok && keptSources["//"+f.Pkg+":"+s.Value] {
						files = append(files, s.Value)
					}
				}
				continue
			}
			for _, elem := range list.List {
				if s, ok := elem.(*bzl.StringExpr); ok {
					manual[s.Value] = true
				} else {
					dynamic = true
				}
			}
		}
	}
	files = slices.DeleteFunc(slices.Clone(files), func(file string) bool { return manual[file] })
	if dynamic && len(files) != 0 {
		return fmt.Errorf("cannot determine which files are already exported by %s; use a literal list in exports_files", f.Path)
	}
	slices.Sort(files)
	value := rule.ExprFromValue(slices.Compact(files))
	if generated != nil {
		if merged := rule.MergeList(value, generated.Args()[0]); merged != nil {
			return generated.UpdateArg(0, merged)
		}
		generated.Delete()
	} else if len(files) > 0 {
		r := rule.NewRule("exports_files", "")
		r.AddComment(marker)
		r.AddArg(value)
		if f == nil {
			result.Gen = append(result.Gen, r)
		} else {
			r.Insert(f)
		}
	}
	return nil
}
