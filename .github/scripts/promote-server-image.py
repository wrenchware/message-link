"""Points stable at one server image build, for messages-server-promote.yml (docs/release.md, "Server image channels").

check:  refuses anything but a build that this repository's image workflow built and published from main, whose commit is still on main;
        writes the image's digest, version, commit and stable tags to GITHUB_OUTPUT.
verify: after the re-tag, every stable tag must name exactly that digest, so stable is byte for byte the image that build published.

Reads GitHub's API and the registry, both read-only; the re-tag itself is the workflow's step between the two.
"""
import functools
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

PACKAGE = 'messages-server'
WORKFLOW = '.github/workflows/messages-server.yml'
EXACT = re.compile(r'sha-([0-9a-f]{40})-run-([0-9]{1,20})-([0-9]{1,4})')
DIGEST = re.compile(r'sha256:[0-9a-f]{64}')
VERSION = re.compile(r'[0-9]+\.[0-9]+\.[0-9]+')
INDEX = ('application/vnd.oci.image.index.v1+json', 'application/vnd.docker.distribution.manifest.list.v2+json')
# What the image workflow runs for; a run for anything else (a pull request) never publishes.
EVENTS = {'push', 'schedule', 'workflow_dispatch'}


class Refused(SystemExit):
    def __init__(self, why):
        super().__init__('Refusing to promote: ' + why)


def request(url, token=None, accept='application/vnd.github+json', method='GET'):
    headers = {'Accept': accept, 'X-GitHub-Api-Version': '2022-11-28'}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    with urllib.request.urlopen(urllib.request.Request(url, method=method, headers=headers), timeout=30) as response:
        return response.headers, response.read()


def api(path, token, accept='application/vnd.github+json'):
    return json.loads(request('https://api.github.com' + path, token, accept)[1])


# The app's project, which holds the version, at a commit. Every image promote accepts is signed, and the first signed
# build came after the project took this path, so no other path is looked for.
APP_PROJECT = 'src/MessageLink.App/MessageLink.App.csproj'


def app_project(repository, commit, token):
    try:
        return request('https://api.github.com/repos/' + repository + '/contents/' + APP_PROJECT + '?ref=' + commit,
                       token, 'application/vnd.github.raw+json')[1].decode('utf-8')
    except urllib.error.HTTPError as error:
        error.close()
        if error.code != 404:
            raise
    raise Refused(commit[:12] + ' has no app project to read its version from.')


def wanted(text):
    """The input of whoever runs the promote workflow: an exact nightly tag (its -google twin too) or a digest, alone or after the image's name."""
    text = text.strip()
    for prefix in ('@', ':'):
        if PACKAGE + prefix in text:
            text = text.split(PACKAGE + prefix, 1)[1]
    if text.endswith('-google'):
        text = text[:-len('-google')]
    if EXACT.fullmatch(text) or DIGEST.fullmatch(text):
        return text
    raise Refused('give the nightly as its exact tag (sha-<commit>-run-<run>-<attempt>) or its digest (sha256:<64 hex>).')


REGISTRY = 'https://ghcr.io'
# A busy or failing registry is asked again a few times, then the run fails: an answer that is not a 404 is never read as "not there", which
# could pass a digest off as one build's alone.
TRANSIENT = {429, 500, 502, 503, 504}
RETRY_DELAY = 2


def registry_request(path, token, accept, method='GET'):
    for attempt in range(3):
        try:
            return request(REGISTRY + path, token, accept, method)
        except urllib.error.HTTPError as error:
            if error.code not in TRANSIENT or attempt == 2:
                raise
            error.close()
            time.sleep(RETRY_DELAY * (attempt + 1))


@functools.cache
def pull_token(owner_package):
    """One anonymous pull grant for the run: what a server pulls with."""
    return json.loads(registry_request('/token?scope=repository:' + owner_package + ':pull&service=ghcr.io', None, 'application/json')[1])['token']


def registry_tags(image):
    """Every tag the public registry lists for the image. The registry rather than the packages API, which the run's own token is not documented
    to read."""
    owner_package = image.split('/', 1)[1]
    token = pull_token(owner_package)
    tags, path = [], '/v2/' + owner_package + '/tags/list?n=1000'
    for _ in range(20):
        headers, body = registry_request(path, token, 'application/json')
        tags += json.loads(body).get('tags') or []
        following = re.match(r'<([^>]+)>;\s*rel="next"', headers.get('Link') or '')
        if not following:
            return tags
        # The registry's own pages only, given relative or absolute.
        path = following.group(1).removeprefix(REGISTRY)
        if not path.startswith('/v2/' + owner_package + '/tags/list?'):
            raise Refused('the registry named a next page elsewhere (' + following.group(1) + ').')
    raise Refused('the registry lists more tags than this reads.')


def registry_digest(image, reference):
    """The digest and media type the public registry serves for a tag or digest, pulled as a server pulls it: with no login. None when it has
    no such tag or digest; any other refusal stops the run."""
    owner_package = image.split('/', 1)[1]
    token = pull_token(owner_package)
    try:
        headers, _ = registry_request('/v2/' + owner_package + '/manifests/' + reference, token, ', '.join(INDEX), 'HEAD')
    except urllib.error.HTTPError as error:
        if error.code != 404:
            raise
        error.close()
        return None, None
    return headers.get('Docker-Content-Digest'), (headers.get('Content-Type') or '').split(';')[0].strip()


def check(env):
    owner = env['GITHUB_REPOSITORY_OWNER']
    repository = env['GITHUB_REPOSITORY']
    image = 'ghcr.io/' + owner.lower() + '/' + PACKAGE
    target = wanted(env['INPUT_IMAGE'])

    # The image's builds: every exact tag (its -google twin too) that names the same digest.
    exact = [tag for tag in registry_tags(image) if EXACT.fullmatch(tag.removesuffix('-google'))]
    if DIGEST.fullmatch(target):
        digest = target
    else:
        digest = next((registry_digest(image, tag)[0] for tag in (target, target + '-google') if tag in exact), None)
    if not digest or not DIGEST.fullmatch(digest):
        raise Refused(target + ' is not an image in the ' + PACKAGE + ' package.')
    builds = {EXACT.fullmatch(tag.removesuffix('-google')).groups() for tag in exact if registry_digest(image, tag)[0] == digest}
    if len(builds) != 1:
        raise Refused(digest + ' has no exact nightly tag, so no build of the image workflow published it.' if not builds
                      else digest + ' carries the tags of more than one build.')
    commit, run_id, attempt = builds.pop()

    # The build: a run of the image workflow on main, for that commit, whose image job published it.
    token = env['GH_TOKEN']
    try:
        run = api('/repos/' + repository + '/actions/runs/' + run_id, token)
    except urllib.error.HTTPError as error:
        error.close()
        raise Refused('run ' + run_id + ' of its tag is not a run in this repository (HTTP ' + str(error.code) + ').')
    if run.get('path') != WORKFLOW or run.get('head_branch') != 'main' or run.get('head_sha') != commit or run.get('event') not in EVENTS:
        raise Refused('run ' + run_id + ' is not the image workflow building ' + commit[:12] + ' from main.')
    jobs = api('/repos/' + repository + '/actions/runs/' + run_id + '/attempts/' + attempt + '/jobs?per_page=100', token)['jobs']
    if not any(job.get('name') == 'image' and job.get('conclusion') == 'success' for job in jobs):
        raise Refused('the image job of run ' + run_id + ', attempt ' + attempt + ', did not succeed.')

    # Still main's: a commit force-pushed away since is not promoted.
    compare = api('/repos/' + repository + '/compare/' + commit + '...' + env['GITHUB_SHA'], token)
    if compare.get('status') not in ('ahead', 'identical'):
        raise Refused(commit[:12] + ' is no longer part of main.')

    project = app_project(repository, commit, token)
    found_version = re.search(r'<Version>([^<]*)</Version>', project)
    app_version = found_version.group(1).strip() if found_version else ''
    if not VERSION.fullmatch(app_version):
        raise Refused('the app version of ' + commit[:12] + ' is not a three-part image tag.')

    # Copied as it is only when it is an index: docker buildx imagetools create returns a single source index unchanged, but wraps a bare manifest in a new one.
    served, kind = registry_digest(image, digest)
    if served != digest or kind not in INDEX:
        raise Refused(digest + ' is not served by the public registry as an image index (' + str(kind) + ').')

    current, _ = registry_digest(image, 'latest')
    # latest alone: the other tags it once moved (latest-google, <version>, <version>-google) are retired.
    tags = ['latest']
    with open(env['GITHUB_OUTPUT'], 'a') as output:
        output.write('image=' + image + '\ndigest=' + digest + '\ncommit=' + commit + '\nversion=' + app_version + '\n')
        output.write('tags<<TAGS\n' + '\n'.join(tags) + '\nTAGS\n')
    summary = ['Promoting ' + image + '@' + digest, '',
               '- Commit ' + commit + ', app ' + app_version + ', built by run ' + run_id + ' (attempt ' + attempt + ', ' + run.get('event') + ', ' + str(run.get('created_at')) + ').',
               '- latest was ' + (current or 'not found') + ('; it is already this image.' if current == digest else '.')]
    print('\n'.join(summary))
    if env.get('GITHUB_STEP_SUMMARY'):
        with open(env['GITHUB_STEP_SUMMARY'], 'a') as file:
            file.write('\n'.join(summary) + '\n')


def verify(env):
    image, digest = env['IMAGE'], env['DIGEST']
    if not DIGEST.fullmatch(digest):
        raise SystemExit('No digest to verify.')
    wrong = []
    for tag in env['TAGS'].split():
        served, _ = registry_digest(image, tag)
        if served != digest:
            wrong.append(tag + ' -> ' + str(served))
    if wrong:
        raise SystemExit('The stable tags do not all name ' + digest + ': ' + ', '.join(wrong))
    line = 'Stable is ' + image + '@' + digest + ' under ' + ', '.join(env['TAGS'].split()) + '.'
    print(line)
    if env.get('GITHUB_STEP_SUMMARY'):
        with open(env['GITHUB_STEP_SUMMARY'], 'a') as file:
            file.write('- ' + line + '\n')


if __name__ == '__main__':
    {'check': check, 'verify': verify}[sys.argv[1]](os.environ)
