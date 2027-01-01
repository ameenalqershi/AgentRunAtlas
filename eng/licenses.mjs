// Prints the licence of every package that a release contains, from the restored packages themselves.
//   node eng/licenses.mjs PROJECT_DIRECTORY
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { homedir } from 'node:os';
import { join } from 'node:path';

const project = process.argv[2];
const text = (directory) => {
  const name = readdirSync(directory).find((file) => /^(licen[cs]e|copying)(\.(txt|md))?$/i.test(file));
  return name ? readFileSync(join(directory, name), 'utf8').trim() : undefined;
};
const entries = [];

const packages = process.env.NUGET_PACKAGES ?? join(homedir(), '.nuget', 'packages');
const seen = new Set();
for (const target of Object.values(JSON.parse(readFileSync(join(project, 'packages.lock.json'), 'utf8')).dependencies))
  for (const [name, { type, resolved }] of Object.entries(target)) {
    if (type === 'Project' || seen.has(name)) continue;
    seen.add(name);
    const directory = join(packages, name.toLowerCase(), resolved);
    // Packages for other platforms are not restored and not shipped.
    if (!existsSync(directory)) continue;
    const spec = readFileSync(join(directory, `${name.toLowerCase()}.nuspec`), 'utf8');
    const read = (tag) => new RegExp(`<${tag}[^>]*>([^<]*)`).exec(spec)?.[1];
    entries.push({ name: `${name} ${resolved}`, license: read('license') ?? read('licenseUrl'), owner: read('copyright') ?? read('authors'), text: text(directory) });
  }

const root = 'apps/web';
const listed = execFileSync(process.platform === 'win32' ? 'npm.cmd' : 'npm', ['ls', '--omit=dev', '--all', '--parseable'], { cwd: root, encoding: 'utf8', shell: process.platform === 'win32' });
for (const directory of [...new Set(listed.split(/\r?\n/).slice(1).filter(Boolean))]) {
  const { name, version, license } = JSON.parse(readFileSync(join(directory, 'package.json'), 'utf8'));
  entries.push({ name: `${name} ${version}`, license, text: text(directory) });
}

const missing = entries.filter((entry) => !entry.license);
if (missing.length) {
  console.error(`No licence is stated for: ${missing.map((entry) => entry.name).join(', ')}`);
  process.exit(1);
}
console.log('This release contains the .NET runtime (MIT, https://github.com/dotnet/runtime) and the packages below.\n');
for (const { name, license, owner, text } of entries.sort((a, b) => (a.name < b.name ? -1 : 1)))
  console.log(`${'='.repeat(78)}\n${name}\nLicence: ${license}${owner ? `\n${owner}` : ''}\n${text ? `\n${text}\n` : ''}`);
