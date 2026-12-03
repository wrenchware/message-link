"""Refuses code and comments that name the tools a change was written or reviewed with, or the agent guide.

The words are kept here only as SHA-256 digests, so this file never names them itself. A line is split into words
(letters, digits and underscores, joined by '.' or '-'); each word, each part of it and each two neighbouring parts
are looked up. A note like "(found in <tool> review)" says who found something instead of why the code is so: say why.
A binary file is refused when it carries an image generator's embedded provenance (C2PA), which is stripped with a
PNG's other metadata chunks before the image is added.

    python3 .github/scripts/word-check.py              every tracked file and every new one git does not ignore
    python3 .github/scripts/word-check.py --self-test  the reader itself, on planted lines

Only what has to name them is left out, each for its reason. An exemption that no longer matches anything fails, so
the list can't grow stale. Runs in CI and in the contract harness (ProvenanceChecks).
"""
import hashlib
import re
import subprocess
import sys

WORDS = frozenset({
    '57de4cf40144bdf7d00010f2f5557a7d642c2b9705309bfade167dd313e2ca93',
    'c857d09db23e6822e3600bc06ad8d58f92ed62bc8efd81c753f77048662cb97d',
    'c70eca6b0f88f44d81a41311647e50fda1ac454ec04ffd442b0eb4743a993131',
    '7d3194f79e645c42e4396dda38be04766810ec6a00d00aced3ffc2a0a1f1a9ef',
    '60965168ce762e949600281ba6d01fee136e5b6e8257b1f216f9025ed324474c',
    '3ea125d0bff386e6754b3782b300016fc79a9cf8f8669c0a5c3db64467ddb681',
    'b951327c37d8a1ed4d5ed18908681f6aca718ecdfe174aa39cf2237547f92fe7',
    '7813670ff886c2f9397c151cf25b097663b3b1edda5c403ebf162982972b2c8e',
})

# Paths that must name them, as git pathspec globs. AGENT stands for the coding agent's folder at the top of the
# repository: a dot and one of the words.
EXEMPT_PATHS = [
    ('AGENT/**', "the coding agent's own settings and skills"),
    ('tools/hooks/**', "the coding agent's own hooks, which name it and the guide they enforce"),
    ('.github/CODEOWNERS', "the agent's folder, whose changes need the maintainer's review"),
    ('docs/**/*.md', 'the working guides, which say how the agents work here'),
    ('*.md', 'the root guide files'),
]

# Files with a line that names the agent's folder as a real path, quoted: in a list of folders to skip like bin and obj
# (its worktrees hold whole copies of the repository), or in the pre-push hook's paths that need no harness run. Only
# that quoted name is allowed there.
EXEMPT_LINES = [
    '.githooks/pre-push',
    'tools/New-ThirdPartyNotices.ps1',
    'tests/MessageLink.ContractTests/RepositoryHygieneChecks.cs',
]
QUOTED_FOLDER = re.compile(r"""(['"])\.([a-z0-9_]+)\1""")

WORD = re.compile(r'[a-z0-9_]+(?:[.-][a-z0-9_]+)*')
RAW = re.compile(r'[A-Za-z0-9_]+(?:[.-][A-Za-z0-9_]+)*')
# Where a name joins words by case or digits (a test method's name), each word is read too.
HUMP = re.compile(r'(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=[0-9])|(?<=[0-9])(?=[A-Za-z])')
PROVENANCE = re.compile(rb'(?i)c2pa|trainedAlgorithmicMedia')


_digests = {}


def digest(word):
    found = _digests.get(word)
    if found is None:
        found = _digests[word] = hashlib.sha256(word.encode()).hexdigest()
    return found


def refused_token(token, words=WORDS):
    pieces = re.split(r'([.-])', token)
    parts = pieces[0::2]
    candidates = {token, *parts}
    candidates.update(parts[i] + pieces[2 * i + 1] + parts[i + 1] for i in range(len(parts) - 1))
    return any(digest(candidate) in words for candidate in candidates)


_humps = {}


def tokens_of(text):
    # Humps fall only inside a run of letters and digits, so splitting each distinct word once gives what splitting the
    # whole text gives, at a fraction of the cost (the Provenance suite's 5 s limit).
    tokens = set()
    for raw in set(RAW.findall(text)):
        found = _humps.get(raw)
        if found is None:
            found = _humps[raw] = {raw.lower(), *WORD.findall(HUMP.sub(' ', raw).lower())}
        tokens |= found
    return tokens


def named(line, words=WORDS):
    """True when the line holds one of the words."""
    return any(refused_token(token, words) for token in tokens_of(line))


def listed(root, pathspecs):
    result = subprocess.run(['git', '-C', root, 'ls-files', '-z', '--cached', '--others', '--exclude-standard', '--', *pathspecs],
                            capture_output=True, check=True)
    return sorted({name for name in result.stdout.decode('utf-8').split('\0') if name})


def hits(root, files, words=WORDS):
    found = []
    clean = set()
    for name in files:
        try:
            with open(root + '/' + name, 'rb') as file:
                data = file.read()
        except (FileNotFoundError, IsADirectoryError):
            continue  # deleted in the working tree, or a submodule
        # A UTF-16 text (some PowerShell scripts are saved so) is read as text, not passed over as binary.
        if data[:2] in (b'\xff\xfe', b'\xfe\xff'):
            data = data.decode('utf-16', 'replace').encode('utf-8')
        if b'\0' in data[:8000]:
            if PROVENANCE.search(data):
                found.append((name, 0, 'embedded AI provenance (C2PA)'))
            continue
        text = data.decode('utf-8', 'replace')
        # Each distinct word is looked up once, and only a file holding a refused one is read line by line.
        tokens = tokens_of(text) - clean
        if not any(refused_token(token, words) for token in tokens):
            clean.update(tokens)
            continue
        for number, line in enumerate(text.splitlines(), 1):
            if named(line, words):
                found.append((name, number, line.strip()))
    return found


def allowed(hit, words=WORDS):
    """A line in an EXEMPT_LINES file that names a word only as a quoted folder name."""
    name, _, line = hit
    return name in EXEMPT_LINES and any(digest(match.group(2)) in words for match in QUOTED_FOLDER.finditer(line.lower())) \
        and not named(QUOTED_FOLDER.sub('', line.lower()), words)


def agent_folder(root):
    folders = {name.split('/', 1)[0] for name in listed(root, [':(glob).*/**'])}
    return next((folder for folder in sorted(folders) if folder.startswith('.') and digest(folder[1:].lower()) in WORDS), None)


def check(root):
    problems = []
    agent = agent_folder(root)
    if agent is None:
        problems.append("The coding agent's folder is not at the top of the repository; drop it from EXEMPT_PATHS.")
    exempt = [(pathspec.replace('AGENT', agent or 'AGENT'), why) for pathspec, why in EXEMPT_PATHS]
    for pathspec, why in exempt:
        if not hits(root, listed(root, [':(glob)' + pathspec])):
            problems.append(pathspec + ' is exempt (' + why + ') but names nothing; drop it from EXEMPT_PATHS.')
    found = hits(root, listed(root, ['.', *(':(exclude,glob)' + pathspec for pathspec, _ in exempt)]))
    for file in EXEMPT_LINES:
        if not any(allowed(hit) and hit[0] == file for hit in found):
            problems.append(file + "'s quoted folder name is gone; drop it from EXEMPT_LINES.")
    refused = [hit for hit in found if not allowed(hit)]
    if refused:
        problems.append('Code or comments name a tool or the agent guide; say why instead of who found it:\n'
                        + '\n'.join(name + ':' + str(number) + ': ' + line for name, number, line in refused))
    return problems


def self_test():
    """The reader on planted lines, with a made-up word in place of the real ones."""
    planted = frozenset({digest('planted'), digest('guide.md'), digest('signed-off-by')})
    cases = [
        ('// Kept for a retry (Planted review).', True),
        ('# See GUIDE.md first.', True),
        ('Signed-off-by: someone', True),
        ('see docs/planted/notes.txt', True),
        ('planted_value = 1', False),
        ('an implanted voice note', False),
        ('the guide says so; md files', False),
        ('await Planted3StandInAsync();', True),
        ('var plantedReviewCount = 0;', True),
        ('class ImplantedVoiceNote', False),
    ]
    wrong = [line for line, expected in cases if named(line, planted) != expected]
    assert not wrong, 'the reader reads these wrong: ' + repr(wrong)
    assert len(WORDS) == 8 and all(re.fullmatch('[0-9a-f]{64}', word) for word in WORDS), 'WORDS is not eight digests'
    file = 'tools/New-ThirdPartyNotices.ps1'
    lines = [(file, "$skip = 'bin', 'obj', '.planted', '.git'", True), (file, '"node_modules", ".planted", "build"', True),
             (file, "# Skips '.planted' (planted review)", False), (file, '# See the planted notes.', False),
             ('src/Other.cs', "'.planted'", False)]
    wrong = [line for name, line, expected in lines if allowed((name, 1, line), planted) != expected]
    assert not wrong, 'the exempt lines read these wrong: ' + repr(wrong)
    assert PROVENANCE.search(b'\x89PNG\0\0caBX\0jumb\0C2PA') and PROVENANCE.search(b'\0trainedAlgorithmicMedia') \
        and not PROVENANCE.search(b'\x89PNG\0\0IDAT\0c2p'), 'the provenance reader reads planted images wrong'
    print('Word check self-test passed.')


if __name__ == '__main__':
    if sys.argv[1:] == ['--self-test']:
        self_test()
        sys.exit(0)
    top = subprocess.run(['git', 'rev-parse', '--show-toplevel'], capture_output=True, text=True, check=True).stdout.strip()
    problems = check(top)
    if problems:
        print('\n'.join(problems), file=sys.stderr)
        sys.exit(1)
    print('No code or comment names a tool or the agent guide, outside ' + str(len(EXEMPT_PATHS)) + ' exempt paths and '
          + str(len(EXEMPT_LINES)) + ' exempt lines.')
