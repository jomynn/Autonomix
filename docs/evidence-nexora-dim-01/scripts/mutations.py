"""Removes one protection at a time from a COPY of the repository and runs the confirmation and completion tests against it.
usage: python3 mutations.py <repo> <scratch-dir>      The repository itself is never changed."""
import subprocess, sys, shutil, os
repo, work = sys.argv[1], sys.argv[2]
FILTER = 'FullyQualifiedName~DeveloperWorkflowTests|FullyQualifiedName~NexoraVerification|FullyQualifiedName~MapApi|FullyQualifiedName~TaskGraph'
MUTATIONS = [
    ('baseline (nothing removed)', None, None, None),
    ('prerequisites are not re-checked at confirmation', 'src/Autonomix.Developer/WorkItemService.Graph.cs',
        'if (wi.NodeId != null && await ConfirmRefusalAsync(project, wi.NodeId, ct) is { } reason)', 'if (false && wi.NodeId != null && await ConfirmRefusalAsync(project, wi.NodeId, ct) is { } reason)'),
    ('the graph write lock is not taken', 'src/Autonomix.Developer/TaskGraph/TaskGraphStore.cs',
        'private readonly SemaphoreSlim _writing = new(1, 1);', 'private readonly SemaphoreSlim _writing = new(1000, 1000);'),
    ('the per-item lock is not taken', 'src/Autonomix.Developer/WorkItemService.Graph.cs',
        'private readonly SemaphoreSlim _standing = new(1, 1);', 'private readonly SemaphoreSlim _standing = new(1000, 1000);'),
    ('completion values are read leniently (trim, any case)', 'src/Autonomix.Developer/TaskGraph/Models.cs',
        ': stored switch\n        {\n            "VerifiedMerge" => CompletionMethod.VerifiedMerge,\n            "OwnerAttested" => CompletionMethod.OwnerAttested,',
        ': stored?.Trim().ToLowerInvariant() switch\n        {\n            "verifiedmerge" => CompletionMethod.VerifiedMerge,\n            "ownerattested" => CompletionMethod.OwnerAttested,'),
]
for name, path, old, new in MUTATIONS:
    shutil.rmtree(work, ignore_errors=True)
    shutil.copytree(repo, work, ignore=shutil.ignore_patterns('.git', 'node_modules', 'bin', 'obj'))
    if path:
        text = open(os.path.join(work, path)).read()
        assert text.count(old) == 1, name
        open(os.path.join(work, path), 'w').write(text.replace(old, new))
    out = subprocess.run(['dotnet', 'test', os.path.join(work, 'tests/Autonomix.Tests'), '--filter', FILTER], capture_output=True, text=True).stdout
    failed = sorted({l.split()[1] for l in out.splitlines() if l.strip().startswith('Failed ')})
    summary = [l for l in out.splitlines() if l.startswith(('Passed!', 'Failed!')) or 'error CS' in l][-1:]
    print(f'{name}: {summary}')
    for t in failed: print('    failed:', t)
