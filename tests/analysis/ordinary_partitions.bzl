"""Ordinary partition lookup sharing and precise producer subsets."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildGraphInfo")
load("//msbuild:graph.bzl", "msbuild_graph_generated")
load("//msbuild/testing:internal.bzl", "PartitionContractsInfo")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

def _config(projects, references):
    return json.encode({
        "Version": 2,
        "Entry": projects[0] + ".csproj",
        "SdkVersion": "11.0.101",
        "RestorePlan": "ProjectOnly",
        "RestoreLockedMode": [],
        "ExecutionEngine": "InProcess",
        "Properties": {"Configuration": "Release"},
        "SharedInputs": [],
        "DefinitionDigests": {project + ".csproj": "0" * 64 for project in projects},
        "Projects": {
            project + ".csproj": {"Inputs": [], "OutputDirectories": [], "Configurations": [{
                "Properties": {"Configuration": "Release"},
                "Inputs": [project + ".csproj"],
                "OutputDirectories": [project],
                "ReferenceBoundary": True,
            }]}
            for project in projects
        },
        "PartitionReferences": references,
    })

def _attrs(projects, references):
    return {
        "runner": ":runner_payload",
        "contract": "contract.json",
        "srcs": ["App.csproj"],
        "project_outputs": {project + ".csproj|net10.0": [project, project + ".dll", "Library"] for project in projects},
        "project_artifacts": {project + ".csproj|net10.0": [project + "/ref/" + project + ".dll", project + "/" + project + ".pdb"] for project in projects},
        "project_inputs": {project + ".csproj": [] for project in projects},
        "project_references": references,
        "split_outputs": True,
        "tags": ["manual"],
    }

def _batch(env, targets):
    batch = targets.contracts[PartitionContractsInfo]
    env.expect.that_int(len(batch.edges)).equals(25)
    env.expect.that_int(len(batch.outputs)).equals(25)
    env.expect.that_bool(hasattr(batch, "reachable")).equals(False)
    isolated = request(targets.contracts, "__Isolated.contract.json")
    for field in ["Projects", "DefinitionDigests", "PartitionReferences"]:
        env.expect.that_collection(isolated[field].keys()).contains_exactly(["Isolated.csproj"])
    root = request(targets.contracts, "__N23.contract.json")
    env.expect.that_collection(root["Projects"].keys()).contains_exactly(["N%d.csproj" % index for index in range(24)])
    graph = targets.root[MSBuildGraphInfo]
    env.expect.that_collection(graph.boundary.products.keys()).contains_exactly(["N23.csproj"])
    env.expect.that_str(type(graph.boundary.product_rows)).equals("depset")
    env.expect.that_int(len(graph.boundary.product_rows.to_list())).equals(24)
    inputs = paths(action(targets.root, "MSBuildGraph").inputs)
    external_dlls = [path for path in inputs if ".graph/files/" in path and path.endswith(".dll")]
    env.expect.that_collection(external_dlls).contains_exactly([
        "tests/analysis/ordinary_scale__N%d.graph/files/N%d/ref/N%d.dll" % (index, index, index)
        for index in range(23)
    ])

def _narrow(env, targets):
    prefix = "tests/analysis/"
    wide = targets.wide[MSBuildGraphInfo].boundary
    middle = targets.middle[MSBuildGraphInfo].boundary
    tail = targets.tail[MSBuildGraphInfo].boundary
    env.expect.that_collection(wide.products.keys()).contains_exactly(["Leaf.csproj", "Spare.csproj"])
    env.expect.that_collection(middle.products.keys()).contains_exactly(["Middle.csproj"])
    env.expect.that_collection([project for project, _ in middle.product_rows.to_list()]).contains_exactly(["Leaf.csproj", "Middle.csproj"])
    env.expect.that_collection(tail.products.keys()).contains_exactly(["Tail.csproj", "Spare.csproj"])
    plans = request(targets.tail, ".selection.json")
    selection = plans.values()[0]
    env.expect.that_collection(selection["ExternalProjects"].keys()).contains_exactly(["Middle.csproj", "Leaf.csproj"])
    inputs = paths(action(targets.tail, "MSBuildGraph").inputs)
    env.expect.that_collection(inputs).contains_at_least([
        prefix + "ordinary_wide.graph/files/Leaf/ref/Leaf.dll",
        prefix + "ordinary_middle.graph/files/Middle/ref/Middle.dll",
    ])
    env.expect.that_collection(inputs).not_contains(prefix + "ordinary_wide.graph/files/Spare/ref/Spare.dll")
    env.expect.that_collection(inputs).not_contains(prefix + "ordinary_wide.graph/files/Leaf/Leaf.dll")

def _diamond(env, target):
    boundary = target[MSBuildGraphInfo].boundary
    env.expect.that_collection(boundary.products.keys()).contains_exactly(["Top.csproj"])
    env.expect.that_collection([project for project, _ in boundary.product_rows.to_list()]).contains_exactly(["Top.csproj", "Left.csproj", "Right.csproj", "Leaf.csproj"])
    inputs = paths(action(target, "MSBuildGraph").inputs)
    env.expect.that_int(len([path for path in inputs if path.endswith("/Leaf/ref/Leaf.dll")])).equals(1)

def ordinary_partition_tests(name):
    """Register shared edge and product-boundary controls.

    Args:
        name: Analysis test prefix.
    """
    projects = ["N%d" % index for index in range(24)] + ["Isolated"]
    references = {project + ".csproj": ["N%d.csproj" % (index - 1)] if index and project != "Isolated" else [] for index, project in enumerate(projects)}
    msbuild_graph_generated(
        name = "ordinary_scale",
        partitions = {project: [project + ".csproj"] for project in projects},
        contract_json = _config(projects, references),
        reference_inputs = True,
        resolve_external_dependencies = True,
        **_attrs(projects, references),
    )
    analysis_test(name = name + "_shared_edges", targets = {"contracts": ":ordinary_scale__contracts", "root": ":ordinary_scale__N23"}, impl = _batch)
    projects = ["Leaf", "Spare", "Middle", "Tail", "SoloTail", "Left", "Right", "Top"]
    references = {
        "Leaf.csproj": [],
        "Spare.csproj": [],
        "Middle.csproj": ["Leaf.csproj"],
        "Tail.csproj": ["Middle.csproj", "Spare.csproj"],
        "SoloTail.csproj": ["Middle.csproj"],
        "Left.csproj": ["Leaf.csproj"],
        "Right.csproj": ["Leaf.csproj"],
        "Top.csproj": ["Left.csproj", "Right.csproj"],
    }
    common = _attrs(projects, references)
    msbuild_graph_generated(name = "ordinary_wide", entry_projects = ["Leaf.csproj", "Spare.csproj"], **common)
    msbuild_graph_generated(name = "ordinary_other_leaf", entry_projects = ["Leaf.csproj"], **common)
    msbuild_graph_generated(name = "ordinary_middle", entry_projects = ["Middle.csproj"], external_projects = [":ordinary_wide"], **common)
    msbuild_graph_generated(name = "ordinary_tail", entry_projects = ["Tail.csproj"], external_projects = [":ordinary_middle"], **common)
    analysis_test(name = name + "_narrowed_ancestor", targets = {"wide": ":ordinary_wide", "middle": ":ordinary_middle", "tail": ":ordinary_tail"}, impl = _narrow)
    msbuild_graph_generated(name = "ordinary_left", entry_projects = ["Left.csproj"], external_projects = [":ordinary_other_leaf"], **common)
    msbuild_graph_generated(name = "ordinary_right", entry_projects = ["Right.csproj"], external_projects = [":ordinary_other_leaf"], **common)
    msbuild_graph_generated(name = "ordinary_top", entry_projects = ["Top.csproj"], external_projects = [":ordinary_left", ":ordinary_right"], **common)
    analysis_test(name = name + "_shared_diamond", target = ":ordinary_top", impl = _diamond)
    msbuild_graph_generated(name = "ordinary_missing_metadata", entry_projects = ["SoloTail.csproj"], external_projects = [":ordinary_middle"], **dict(common, reference_inputs = True, resolve_external_dependencies = True))
    failure_test(name + "_missing_metadata_test", ":ordinary_missing_metadata", "Missing partition reference products: Middle.csproj|net10.0")
    for suffix, entry, producers, message in [
        ("conflict", "Middle.csproj", [":ordinary_wide", ":ordinary_other_leaf"], "Multiple producers for external project: Leaf.csproj"),
        ("entry", "Leaf.csproj", [":ordinary_wide"], "Cannot use an external project as an entry: Leaf.csproj"),
        ("unused", "Spare.csproj", [":ordinary_other_leaf"], "External graph has no owned project reachable from this selection"),
        ("unknown", "Unknown.csproj", [], "Unknown synchronized project: Unknown.csproj"),
    ]:
        msbuild_graph_generated(name = "ordinary_" + suffix, entry_projects = [entry], external_projects = producers, **common)
        failure_test(name + "_" + suffix + "_test", ":ordinary_" + suffix, message)
