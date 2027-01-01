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
	perProject bool
	rules      map[string][]*rule.Rule
	exports    map[string][]string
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

func newWorkspace(projects []project, o options) (*workspace, error) {
	w := &workspace{perProject: o.perProject, rules: map[string][]*rule.Rule{}, exports: map[string][]string{}}
	// Each project and each directory supplying external inputs becomes a
	// package. Keep nested sources local unless a BUILD file intervenes.
	seen := map[string]bool{}
	for _, p := range projects {
		pkg := w.pkg(p.Path)
		w.rules[pkg] = nil
		for _, file := range slices.Concat(p.OwnedSources, p.SharedSources) {
			dir := directory(file)
			if pkg != "" && !strings.HasPrefix(file, pkg+"/") {
				w.rules[dir] = nil
				continue
			}
			for ; dir != pkg && !seen[dir] && o.hasPackage != nil; dir = directory(dir) {
				seen[dir] = true
				exists, err := o.hasPackage(dir)
				if err != nil {
					return nil, err
				}
				if exists {
					if !o.perProject {
						return nil, fmt.Errorf("%s crosses package //%s; use # gazelle:msbuild_layout per_project or move the nested BUILD file", file, dir)
					}
					w.rules[dir] = nil
				}
			}
		}
	}
	return w, nil
}

func (w *workspace) source(pkg, file string) string {
	owner := w.pkg(file)
	for owner != "" {
		if _, ok := w.rules[owner]; ok {
			break
		}
		owner = w.pkg(owner)
	}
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
		err = mergeExports(&result, f, w.exports[pkg])
	}
	return result, err
}

// exports_files has no name and uses a positional list. Gazelle's normal
// named-attribute merger cannot distinguish it from a handwritten export.
func mergeExports(result *language.GenerateResult, f *rule.File, files []string) error {
	var generated *rule.Rule
	manual := map[string]bool{}
	if f != nil {
		for _, r := range f.Rules {
			if r.Kind() != "exports_files" || len(r.Args()) != 1 {
				continue
			}
			list, ok := r.Args()[0].(*bzl.ListExpr)
			if !ok {
				continue
			}
			if slices.Contains(r.Comments(), marker) && !r.ShouldKeep() && !rule.ShouldKeep(list) {
				if generated != nil {
					return fmt.Errorf("multiple generated exports_files in %s", f.Path)
				}
				generated = r
				continue
			}
			for _, elem := range list.List {
				if s, ok := elem.(*bzl.StringExpr); ok {
					manual[s.Value] = true
				}
			}
		}
	}
	files = slices.DeleteFunc(slices.Clone(files), func(file string) bool { return manual[file] })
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
