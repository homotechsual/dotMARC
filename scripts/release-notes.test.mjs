import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {test} from 'node:test';

test('prepare gives release notes the version tag without guessing change categories', () => {
  const root = mkdtempSync(join(tmpdir(), 'dotmarc-release-notes-'));
  try {
    mkdirSync(join(root, 'scripts'));
    mkdirSync(join(root, 'website', 'blog'), {recursive: true});
    for (const file of ['release.mjs', 'release-tags.mjs']) {
      copyFileSync(new URL(file, import.meta.url), join(root, 'scripts', file));
    }
    for (const [version, tag] of [['1.0.0', 'major'], ['0.15.0', 'minor'], ['0.14.2', 'patch']]) {
      writeFileSync(join(root, 'Directory.Build.props'), `<VersionPrefix>${version}</VersionPrefix>`);
      execFileSync(process.execPath, [join(root, 'scripts', 'release.mjs'), 'prepare', version]);
      const file = readdirSync(join(root, 'website', 'blog')).find(file => file.endsWith(`v${version.replaceAll('.', '-')}.mdx`));
      const contents = readFileSync(join(root, 'website', 'blog', file), 'utf8');
      assert.match(contents, new RegExp(`^tags: \\[release, ${tag}\\]$`, 'm'));
    }
  } finally {
    rmSync(root, {recursive: true, force: true});
  }
});
