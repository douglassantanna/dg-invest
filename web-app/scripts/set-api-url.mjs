import fs from 'node:fs';
import path from 'node:path';

const targetEnv = (process.argv[2] ?? '').trim().toLowerCase();
const rawBaseUrl = (process.argv[3] ?? process.env.AZURE_API_BASE_URL ?? '').trim();

const envFiles = {
  production: 'src/environments/environment.ts',
  staging: 'src/environments/environment.staging.ts',
};

const relativeFile = envFiles[targetEnv];
if (!relativeFile) {
  console.error(`Unsupported environment "${targetEnv}". Expected "staging" or "production".`);
  process.exit(1);
}

if (!rawBaseUrl) {
  console.error('AZURE_API_BASE_URL is required.');
  process.exit(1);
}

let parsedUrl;
try {
  parsedUrl = new URL(rawBaseUrl);
} catch {
  console.error(`Invalid AZURE_API_BASE_URL: "${rawBaseUrl}".`);
  process.exit(1);
}

if (parsedUrl.protocol !== 'https:' && parsedUrl.protocol !== 'http:') {
  console.error(`AZURE_API_BASE_URL must use http or https, got "${parsedUrl.protocol}".`);
  process.exit(1);
}

const normalized = rawBaseUrl.replace(/\/+$/, '');
const apiUrl = normalized.endsWith('/api') ? normalized : `${normalized}/api`;

const filePath = path.resolve(process.cwd(), relativeFile);
const original = fs.readFileSync(filePath, 'utf8');
const pattern = /(apiUrl:\s*['"])([^'"]+)(['"])/;

if (!pattern.test(original)) {
  console.error(`Could not find apiUrl entry in ${relativeFile}.`);
  process.exit(1);
}

const updated = original.replace(pattern, (_, prefix, _old, suffix) => `${prefix}${apiUrl}${suffix}`);
fs.writeFileSync(filePath, updated, 'utf8');
console.log(`Configured ${relativeFile} -> ${apiUrl}`);
