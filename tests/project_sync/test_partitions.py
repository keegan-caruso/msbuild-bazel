"""Exercise the public ProjectSync partition report with real SDK project graphs."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from test_sync import DOTNET, RUNNER, SDK


class PartitionTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.settings = {'projectDefaults': {'referenceBoundary': True,
                                             'properties': {'DisableTransitiveProjectReferences': 'true'}}}
        self.write_graph({'App': ['B', 'A'], 'B': ['Shared'], 'A': ['Shared'], 'Shared': []})

    def write_graph(self, edges):
        for name, children in edges.items():
            folder = self.root / name
            folder.mkdir(exist_ok=True)
            references = ''.join(f'<ProjectReference Include="../{child}/{child}.csproj"/>' for child in children)
            (folder / (name + '.csproj')).write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
                '</PropertyGroup><ItemGroup>' + references + '</ItemGroup></Project>')
            (folder / 'Code.cs').write_text(f'public class {name} {{}}')

    def sync(self, *flags, success=True):
        (self.root / 'mappings.json').write_text(json.dumps(self.settings))
        result = subprocess.run([DOTNET, RUNNER, self.root, SDK / 'sdk/11.0.100', 'App/App.csproj',
                                 '--mappings', 'mappings.json', *flags], text=True, capture_output=True)
        self.assertEqual(result.returncode == 0, success, result.stdout + result.stderr)
        return result.stdout + result.stderr

    def report(self, *flags):
        lines = self.sync('--partition-report', *flags).splitlines()
        return json.loads(next(line.split(' ', 1)[1] for line in lines if line.startswith('PROJECT_SYNC_PARTITIONS ')))

    def test_report_matches_boundaries_and_leaves_generation_unchanged(self):
        self.assertNotIn('PROJECT_SYNC_PARTITIONS', self.sync())
        data = self.report('--check')
        self.assertTrue(data['eligible'])
        self.assertEqual(1, data['version'])
        self.assertNotIn(str(self.root), json.dumps(data))
        projects = {p['path']: p for p in data['projects']}
        self.assertEqual(sorted(projects), list(projects))
        app = projects['App/App.csproj']
        self.assertEqual(['A/A.csproj', 'B/B.csproj'], app['references'])
        self.assertEqual((3, 2, 0), (app['dependencies'], app['depth'], app['consumers']))
        leaf = projects['Shared/Shared.csproj']
        self.assertEqual((2, 1, 102), (leaf['consumers'], leaf['sourceCount'], leaf['compileCost']))
        self.assertFalse(leaf['needsImplementation'])
        self.assertTrue(projects['B/B.csproj']['needsImplementation'])
        (self.root / 'Shared/Code.cs').write_text('public class Shared { private int x; }')
        again = self.report('--check')
        self.assertEqual(data['graphId'], again['graphId'])
        self.assertGreater(again['projects'][-1]['sourceBytes'], leaf['sourceBytes'])
        self.settings['projectDefaults'].pop('properties')
        changed = self.report()
        self.assertNotEqual(data['graphId'], changed['graphId'])
        self.assertFalse(any(p['needsImplementation'] for p in changed['projects']))

    def test_ineligible_graph_has_no_partial_report(self):
        self.settings['projectDefaults']['referenceBoundary'] = False
        data = self.report()
        self.assertFalse(data['eligible'])
        self.assertIsNone(data['projects'])
        self.assertIsNone(data['graphId'])

    def fanout(self, width=6):
        edges = {'App': [f'Branch{i}' for i in range(width)], 'Shared': []}
        for i in range(width):
            leaves = [f'Leaf{i}_{j}' for j in range(width)]
            edges[f'Branch{i}'] = ['Shared', *leaves]
            edges.update({leaf: [] for leaf in leaves})
        self.write_graph(edges)

    def test_automatic_ownership_is_total_and_deterministic(self):
        self.assertIsNone(self.report()['plan']['groups'])
        self.fanout()
        report = self.report()
        plan = report['plan']
        groups = plan['groups']
        declaration = self.root / 'graph.generated.bzl'
        generated = declaration.read_text()
        self.assertEqual(groups, json.loads(generated.split('automatic_partitions = ')[1].splitlines()[0].rstrip(',')))
        (self.root / 'Shared/Code.cs').write_text('public class Shared { int X() => 2; }')
        edited = self.report('--check')
        self.assertEqual(plan, edited['plan'])
        self.assertEqual(generated, declaration.read_text())
        self.assertEqual(8, len(groups))
        self.assertIn(['Shared/Shared.csproj'], groups.values())
        self.assertIn(['App/App.csproj'], groups.values())
        self.assertCountEqual([p for group in groups.values() for p in group],
                              [p['path'] for p in report['projects']])
        self.assertLess(plan['estimate']['score'], plan['whole']['score'])
        self.assertLessEqual(plan['estimate']['clean'] * 100, 105 * plan['whole']['clean'])
        self.write_graph({'App': [f'Branch{i}' for i in reversed(range(6))]})
        self.assertEqual(edited, self.report())
        self.settings['partitioning'] = {'parallelism': 1}
        self.assertIn('stale', self.sync('--check', success=False).lower())
        self.assertIsNone(self.report()['plan']['groups'])
        self.assertNotIn('automatic_partitions = ', declaration.read_text())
        self.settings['partitioning'] = {'maxPartitions': 7}
        self.assertIsNone(self.report()['plan']['groups'])

    def test_compact_name_collision_keeps_both_owners(self):
        # Both paths have SHA-256 prefix 2d5b.
        self.write_graph({'App': ['Branch93', 'Branch352'], 'Branch93': [], 'Branch352': []})
        self.settings['partitioning'] = {'pinnedGroups': {'entry': ['App/App.csproj']}}
        groups = self.report()['plan']['groups']
        self.assertEqual(3, len(groups))
        self.assertIn('auto_2d5b', groups)
        self.assertIn(['Branch93/Branch93.csproj'], groups.values())
        self.assertIn(['Branch352/Branch352.csproj'], groups.values())
        self.write_graph({'App': ['Branch352', 'Branch93']})
        self.assertEqual(groups, self.report()['plan']['groups'])

    def test_pins_are_exact_and_stable(self):
        self.settings['partitioning'] = {'pinnedGroups': {'core': ['B/B.csproj', 'A/A.csproj']}}
        plan = self.report()['plan']
        self.assertEqual('pinned', plan['reason'])
        self.assertEqual(['A/A.csproj', 'B/B.csproj'], plan['groups']['core'])
        self.assertEqual(3, len(plan['groups']))
        self.assertEqual(plan, self.report('--check')['plan'])
        self.assertIn('"core":["A/A.csproj","B/B.csproj"]', (self.root / 'graph.generated.bzl').read_text())

    def test_fail_closed_pins_and_options(self):
        for settings in [
                None, {'extra': 1}, {'maxPartitions': 0}, {'parallelism': 129},
                {'maxProjectsPerPartition': -1}, {'pinnedGroups': None},
                {'pinnedGroups': {'bad.name': ['A/A.csproj']}},
                {'pinnedGroups': {'auto_bad': ['A/A.csproj']}},
                {'pinnedGroups': {'core': ['A/A.csproj'], 'dup': ['A/A.csproj']}},
                {'pinnedGroups': {'core': ['Missing.csproj']}},
                {'pinnedGroups': {'core': []}},
                {'pinnedGroups': {'cycle': ['App/App.csproj', 'Shared/Shared.csproj']}},
                {'maxPartitions': 1, 'pinnedGroups': {'core': ['Shared/Shared.csproj']}}]:
            with self.subTest(settings=settings):
                self.settings['partitioning'] = settings
                self.sync(success=False)
        self.assertFalse((self.root / 'graph.generated.bzl').exists())

    def test_non_library_cannot_be_external(self):
        path = self.root / 'Shared/Shared.csproj'
        path.write_text(path.read_text().replace('</PropertyGroup>', '<OutputType>Exe</OutputType></PropertyGroup>'))
        self.settings['partitioning'] = {'pinnedGroups': {'exe': ['Shared/Shared.csproj']}}
        self.assertIn('library split', self.sync('--partition-report', success=False))

    def test_hot_profile_isolates_a_private_leaf_and_preserves_pins(self):
        self.fanout(8)
        graph = self.report()
        hot = 'Leaf1_0/Leaf1_0.csproj'
        profile = {'version': 1, 'graphId': graph['graphId'], 'projects': {
            hot: {'bodyEdits': 5000, 'apiEdits': 0, 'compileCost': 115}}}
        self.settings['partitioning'] = {'profile': profile}
        self.assertIn('stale', self.sync('--check', success=False).lower())
        optimized = self.report()
        self.assertEqual('profile isolation', optimized['plan']['reason'])
        self.assertTrue(optimized['plan']['profiled'])
        self.assertNotIn([hot], graph['plan']['groups'].values())
        self.assertIn([hot], optimized['plan']['groups'].values())
        self.assertEqual(optimized, self.report('--check'))
        self.assertEqual(graph['graphId'], optimized['graphId'])
        profile['projects'][hot]['bodyEdits'] = 9
        self.assertEqual(graph['plan']['groups'], self.report()['plan']['groups'])
        profile['projects'][hot]['bodyEdits'] = 5000
        self.settings['partitioning']['pinnedGroups'] = {'pair': [hot, 'Leaf1_1/Leaf1_1.csproj']}
        self.assertEqual([hot, 'Leaf1_1/Leaf1_1.csproj'], self.report()['plan']['groups']['pair'])

    def test_api_edits_keep_leaf_and_consumer_together(self):
        self.fanout(8)
        graph = self.report()
        hot, parent = 'Leaf1_0/Leaf1_0.csproj', 'Branch1/Branch1.csproj'
        self.settings['partitioning'] = {'profile': {'version': 1, 'graphId': graph['graphId'],
            'projects': {hot: {'apiEdits': 500}}}}
        plan = self.report()['plan']
        groups = plan['groups']
        self.assertEqual('profile pair', plan['reason'])
        self.assertIn(sorted([hot, parent]), groups.values())
        self.assertIn([f'Leaf1_{i}/Leaf1_{i}.csproj' for i in range(1, 8)], groups.values())
        self.assertEqual(plan, self.report('--check')['plan'])
        self.assertLessEqual(plan['estimate']['clean'] * 100, graph['plan']['estimate']['clean'] * 105)
        self.settings['partitioning']['maxPartitions'] = len(graph['plan']['groups'])
        self.assertEqual(graph['plan']['groups'], self.report()['plan']['groups'])

    def test_hot_profile_respects_the_regular_clean_budget(self):
        self.fanout()
        graph = self.report()
        hot = 'Leaf1_0/Leaf1_0.csproj'
        profile = {'version': 1, 'graphId': graph['graphId'],
                   'projects': {hot: {'bodyEdits': 5000}}}
        self.settings['partitioning'] = {'profile': profile}
        # At the default setup cost, splitting this leaf would add more
        # than 5% to the predicted clean cost of the eight regular groups.
        self.assertEqual(graph['plan']['groups'], self.report()['plan']['groups'])
        profile['setupCost'] = 100
        self.assertIn([hot], self.report()['plan']['groups'].values())

    def test_explicit_costs_and_invalid_profiles(self):
        report = self.report()
        profile = {'version': 1, 'graphId': report['graphId'], 'setupCost': 10,
                   'projects': {'A/A.csproj': {'compileCost': 7}}}
        self.settings['partitioning'] = {'profile': profile}
        self.assertEqual(10 + 7 + 3 * 102, self.report()['plan']['whole']['clean'])
        for bad in [None, {}, dict(profile, version=2, Version=1), dict(profile, version=2), dict(profile, graphId='stale'),
                    dict(profile, unknown=10), dict(profile, setupCost=0), dict(profile, externalCost=-1),
                    dict(profile, projects={'stale': {}}), dict(profile, projects={'A/A.csproj': None}),
                    dict(profile, projects={'A/A.csproj': {'bodyEdits': -1}}),
                    dict(profile, projects={'A/A.csproj': {'apiEdits': 1000001}}),
                    dict(profile, projects={'A/A.csproj': {'compileCost': 0}}),
                    dict(profile, projects={p['path']: {'apiEdits': 0, 'bodyEdits': 0} for p in report['projects']})]:
            with self.subTest(profile=bad):
                self.settings['partitioning']['profile'] = bad
                self.sync(success=False)
        self.settings['partitioning']['profile'] = profile
        self.write_graph({'App': ['A']})
        self.assertIn('graphId', self.sync(success=False))

    def test_profile_conversion_and_validation(self):
        # Calibrate against a real synchronized graph with synthetic action
        # times so the inferred coefficients are independent of host speed.
        self.fanout(8)
        graph = self.report()
        groups = graph['plan']['groups']
        graph['benchmarkGroups'] = groups
        (self.root / 'graph.json').write_text(json.dumps(graph))
        actions = []
        for name, members in groups.items():
            count = len(members)
            external = len(graph['projects']) - 1 if members == ['App/App.csproj'] else int(count > 1)
            actions.append({'target': name, 'compilerTasks': count, 'executionSeconds': count * 0.12,
                            'actionSeconds': 0.42 + count * 0.12 + 0.009 * external, 'externalCount': external})
        (self.root / 'seed.profile.gz').touch()
        seed = self.root / 'seed.json'
        seed.write_text(json.dumps({'actions': actions}))
        edits = self.root / 'edits.json'
        edits.write_text(json.dumps({'Leaf1_0/Leaf1_0.csproj': {'bodyEdits': 5000}}))
        script = Path(__file__).resolve().parents[1] / 'graph_build/partition_profile.py'
        command = [sys.executable, script, self.root, '--edits', edits]
        profile = json.loads(subprocess.check_output(command))
        self.assertEqual(420, profile['setupCost'])
        self.assertEqual(9, profile['externalCost'])
        self.assertEqual(120, profile['projects']['App/App.csproj']['compileCost'])
        self.settings['partitioning'] = {'profile': profile}
        self.assertEqual('profile isolation', self.report()['plan']['reason'])
        seed.write_text(json.dumps({'actions': actions[1:]}))
        self.assertNotEqual(0, subprocess.run(command, capture_output=True).returncode)
