#!/usr/bin/env node
'use strict';
// Signs InfoPanel's own files and its installer through Bamboo
// (bamboodeploy.com, issue 184) in bounded stages, so a release never waits
// on Bamboo's review for hours, and finds the unsigned files an earlier run
// of this workflow carried. Node,
// no dependencies but Bamboo's CLI package, whose client library it loads.
//
//   node scripts/sign-release.cjs sign --cli <Bamboo CLI package folder>
//       --record <check-signatures record.json> [--wait-minutes 45] [--interval-seconds 30]
//       [--poll-timeout-seconds 30] [--download-timeout-seconds 600] [--ids <file ids.json>]
//   node scripts/sign-release.cjs find-state --name <artifact name> [--newest]
//       [--workflow .github/workflows/dotnet-desktop.yml]
//
// sign: for each file the record lists (each must be a regular file inside
// the workspace), uploads it and reads its state. Bamboo answers known bytes
// with the same file id only on its single-request upload; a file over 95 MiB
// goes through init, storage and finalize and gets a new id each time. So
// with --ids, a file whose id an earlier run kept there is looked up by that
// id first: when Bamboo's status shows the same SHA-256 as the local file,
// that id is used and nothing is uploaded; when it shows no hash, another
// one, or no such file, the file is uploaded as usual and its new id kept.
// The ids file is written back after the uploads, whatever the outcome
// (temporary name, then rename; record paths, file ids and hashes only), and
// the step output ids-written=true says it was. done: nothing asked; queued, signing, pending:
// nothing asked; no sign job at all: asks for a signature once, a single
// request that is never repeated in the run (when its outcome is unclear,
// Bamboo's status decides); failed, denied, canceled, or a sign job that
// shows anything without a known state: exit 1. Then polls until every file
// is done or the wait ends. The wait counts from the start, uploads
// included; every request to Bamboo starts through one gate, and none starts
// once the wait has ended, whatever answer just came in; each look at a
// status and the sign request have their own time limit, and an answer that
// fails (no connection, cut or stalled, not JSON, 429, 5xx) means "not known
// this time". All done: downloads every signed copy over its own file (each
// within its own time limit; a failure is exit 1) and sets the step output
// signed=true. Otherwise nothing is downloaded and signed=false (exit 0): a
// later run carries on where this one stopped. Each file's state goes to the
// log and the job summary.
//
// The key: read only from the BAMBOO_API_KEY environment variable and handed
// to Bamboo's client in this process (so no .bamboorc is read). Never an
// argument, never printed, logged or written to a file, an output or the
// summary. Every line this script writes, Bamboo's and GitHub's error text
// included, has the key and GitHub's token masked in every form: whole, its
// first 12 and last 8 characters, its base64 and base64url.
//
// find-state: picks this repository's push or manual runs of the workflow on
// this ref name and commit (the current run included), oldest first (with
// --newest, newest first: for a file a later run may have replaced), and
// writes the first one holding an unexpired artifact of that name as the step
// output run-id (empty when none). A list is complete only when the items
// read equal the count GitHub gives; anything else (an answer without its
// list or count, a short page, a count that changes, more than ten pages) is
// an error. The workflow names each
// artifact with the ref's kind (branch or tag), so a branch and a tag of one
// name never share state. GitHub's token comes from GH_TOKEN.
//
// Exit codes: 0 done or waiting, 1 an error, 2 wrong arguments.

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

const CLI_NAME = '@bamboodeploy/cli';
const CLI_VERSION = '1.2.0';
const DEFAULT_WORKFLOW = '.github/workflows/dotnet-desktop.yml';
const WAITING = new Set(['queued', 'signing', 'pending']);
const FAILED = new Set(['failed', 'denied', 'canceled']);
// A file whose status this run never read, and one whose sign request had no
// clear answer when the wait ended.
const NOT_CHECKED = 'not checked';
const SENT_UNKNOWN = 'sign request sent, outcome unknown';

// ---------- output, with every secret masked ----------

// Every form of a secret that could reach a log: the whole secret, its first
// 12 and last 8 characters, and its base64 and base64url at each of the three
// alignments it can sit at inside a longer encoded text. Longest first.
function secretForms() {
  const forms = new Set();
  for (const secret of [process.env.BAMBOO_API_KEY, process.env.GH_TOKEN]) {
    if (!secret || secret.length < 8) continue;
    forms.add(secret);
    forms.add(secret.slice(0, 12));
    forms.add(secret.slice(-8));
    const bytes = Buffer.from(secret, 'utf8');
    forms.add(bytes.toString('base64'));
    forms.add(bytes.toString('base64url'));
    for (let skip = 0; skip < 3; skip++) {
      const part = bytes.subarray(skip, skip + Math.floor((bytes.length - skip) / 3) * 3);
      if (part.length < 6) continue;
      forms.add(part.toString('base64'));
      forms.add(part.toString('base64url'));
    }
  }
  return [...forms].filter(f => f.length >= 8).sort((a, b) => b.length - a.length);
}

function mask(text) {
  let s = String(text);
  for (const form of secretForms()) s = s.split(form).join('***');
  return s.replace(/bd_live_[0-9A-Za-z]*/g, '***');
}

class Usage extends Error {}
// Its message is masked when made, so no thrown text carries a secret.
class Failure extends Error {
  constructor(message) { super(mask(message)); }
}

const say = line => process.stdout.write(mask(line) + '\n');
const sayError = line => process.stderr.write(mask(process.env.GITHUB_ACTIONS === 'true' ? `::error::${line}` : `Error: ${line}`) + '\n');

// Ends the process once what was written has gone out: used when a request
// left behind (a download past its time limit) would keep it alive.
function exitNow(code) {
  process.exitCode = code;
  process.stdout.write('', () => process.stderr.write('', () => process.exit(code)));
}

function setOutput(name, value) {
  say(`${name}=${value}`);
  if (process.env.GITHUB_OUTPUT) fs.appendFileSync(process.env.GITHUB_OUTPUT, mask(`${name}=${value}`) + '\n', 'utf8');
}

function addSummary(text) {
  if (process.env.GITHUB_STEP_SUMMARY) fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, mask(text), 'utf8');
}

const cell = v => String(v === undefined || v === null || v === '' ? '-' : v).replace(/[\r\n]+/g, ' ').replace(/\|/g, '\\|');

// ---------- arguments ----------

// known: options that take a value; flags: options that take none.
function parseArgs(argv, known, flags = []) {
  const opts = {};
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (!a.startsWith('--')) throw new Usage('unexpected argument (options start with --)');
    const k = a.slice(2);
    if (flags.includes(k)) { opts[k] = true; continue; }
    if (!known.includes(k)) throw new Usage(`unknown option --${k.replace(/[^A-Za-z0-9-]/g, '?').slice(0, 40)}`);
    if (i + 1 >= argv.length) throw new Usage(`--${k} needs a value`);
    opts[k] = argv[++i];
  }
  return opts;
}

function number(opts, k, fallback, { min, above }) {
  if (opts[k] === undefined) return fallback;
  const n = Number(opts[k]);
  if (opts[k].trim() === '' || !Number.isFinite(n) || (min !== undefined && n < min) || (above !== undefined && n <= above)) {
    throw new Usage(`--${k} needs a number${above !== undefined ? ` above ${above}` : ` of at least ${min}`}`);
  }
  return n;
}

const sleep = ms => new Promise(r => setTimeout(r, ms));

// ---------- sign ----------

function loadClient(cliDir) {
  const pkgFile = path.join(cliDir, 'package.json');
  let pkg;
  try {
    pkg = JSON.parse(fs.readFileSync(pkgFile, 'utf8'));
  } catch (e) {
    throw new Failure(`can't read Bamboo's client package ${pkgFile}: ${e.message}`);
  }
  say(`Bamboo client: ${pkg.name} ${pkg.version} (expected ${CLI_NAME} ${CLI_VERSION}) in ${cliDir}`);
  if (pkg.name !== CLI_NAME || pkg.version !== CLI_VERSION) throw new Failure(`Bamboo's client is ${pkg.name} ${pkg.version}, not ${CLI_NAME} ${CLI_VERSION}`);
  const main = path.resolve(cliDir, pkg.main || 'lib/api.js');
  if (!main.startsWith(path.resolve(cliDir) + path.sep)) throw new Failure(`Bamboo's client names a main outside its folder: ${pkg.main}`);
  const lib = require(main);
  if (typeof lib.BambooClient !== 'function') throw new Failure(`Bamboo's client library has no BambooClient: ${main}`);
  return lib.BambooClient;
}

// The record's files, each resolved (symbolic links followed) and held to the
// workspace (GITHUB_WORKSPACE, else the current folder): a path outside it,
// or one that isn't a regular file, stops the run before any request.
function readRecord(recordFile) {
  let doc;
  try {
    doc = JSON.parse(fs.readFileSync(recordFile, 'utf8').replace(/^\uFEFF/, ''));
  } catch (e) {
    throw new Failure(`can't read the record ${recordFile}: ${e.message}`);
  }
  const files = doc && Array.isArray(doc.files) ? doc.files.map(f => f && f.path) : null;
  if (!files || files.length === 0) throw new Failure(`the record ${recordFile} lists no files`);
  const wsGiven = process.env.GITHUB_WORKSPACE || process.cwd();
  let workspace;
  try { workspace = fs.realpathSync.native(wsGiven); } catch (e) { throw new Failure(`can't resolve the workspace ${wsGiven}: ${e.code || e.message}`); }
  return files.map(f => {
    if (typeof f !== 'string' || f === '') throw new Failure(`the record ${recordFile} has an entry without a path`);
    let real;
    try { real = fs.realpathSync.native(f); } catch (e) { throw new Failure(`missing file: ${f}`); }
    const rel = path.relative(workspace, real);
    if (rel === '' || rel === '..' || rel.startsWith('..' + path.sep) || path.isAbsolute(rel)) {
      throw new Failure(`${f} is outside the workspace ${workspace} (it resolves to ${real}): nothing was sent to Bamboo`);
    }
    if (!fs.statSync(real).isFile()) throw new Failure(`${f} is not a regular file: nothing was sent to Bamboo`);
    return { key: f, real };
  });
}

// ---------- the file ids kept between runs ----------

const FILE_ID = /^[A-Za-z0-9_-]{1,128}$/;
const SHA256 = /^[0-9a-f]{64}$/;

// The ids file: { "<record path>": { "fileId": "...", "sha256": "..." } }.
// Missing: nothing kept yet. One that can't be read or holds another shape
// is left aside (every file is uploaded as usual), and so is an entry that
// isn't an id and a hash; the run says which.
function readIds(idsFile) {
  const ids = new Map();
  if (!idsFile) return ids;
  if (!fs.existsSync(idsFile)) {
    say(`No file ids kept by an earlier run (${idsFile})`);
    return ids;
  }
  let doc;
  try {
    doc = JSON.parse(fs.readFileSync(idsFile, 'utf8').replace(/^\uFEFF/, ''));
  } catch (e) {
    say(`The file ids ${idsFile} can't be read (${e.message}): every file is uploaded`);
    return ids;
  }
  if (!doc || typeof doc !== 'object' || Array.isArray(doc)) {
    say(`The file ids ${idsFile} are not a map of record paths: every file is uploaded`);
    return ids;
  }
  for (const [key, v] of Object.entries(doc)) {
    if (v && typeof v === 'object' && typeof v.fileId === 'string' && FILE_ID.test(v.fileId) && typeof v.sha256 === 'string' && SHA256.test(v.sha256)) {
      ids.set(key, { fileId: v.fileId, sha256: v.sha256 });
    } else {
      say(`The file ids ${idsFile} hold no usable id for ${key}: it is uploaded`);
    }
  }
  say(`File ids kept by an earlier run: ${ids.size}`);
  return ids;
}

// Writes the ids back (temporary name, then rename): what the file held, with
// each file this run has an id for set to that id and its local hash. Only
// record paths, ids and hashes; a text that any form of a secret would show
// in is not written at all.
function writeIds(idsFile, kept, rows) {
  const map = new Map(kept);
  for (const r of rows) if (r.id) map.set(r.key, { fileId: r.id, sha256: r.sha256 });
  if (map.size === 0) return false;
  const doc = {};
  for (const [key, v] of map) doc[key] = { fileId: v.fileId, sha256: v.sha256 };
  const text = JSON.stringify(doc, null, 2) + '\n';
  if (mask(text) !== text) throw new Failure(`the file ids would show a form of a secret: ${idsFile} was not written`);
  const tmp = `${idsFile}.${process.pid}.tmp`;
  fs.writeFileSync(tmp, text, 'utf8');
  fs.renameSync(tmp, idsFile);
  say(`Kept ${map.size} file id(s) in ${idsFile}`);
  return true;
}

function sha256File(file) {
  return new Promise((resolve, reject) => {
    const hash = crypto.createHash('sha256');
    fs.createReadStream(file).on('data', c => hash.update(c)).on('error', reject).on('end', () => resolve(hash.digest('hex')));
  });
}

const present = v => v !== undefined && v !== null && v !== '';

// Takes Bamboo's status of one file into the row; exit 1 on a hash mismatch,
// a finished job that didn't sign, or a sign job in a state this script
// doesn't know. Bamboo reports the hash as scan.sha256 (a top-level sha256 is
// honoured too); every hash given is compared, none given is said in the row.
function takeStatus(row, s) {
  if (!s || typeof s !== 'object') throw new Failure(`${row.name}: Bamboo's status of file ${row.id} is not an object`);
  const hashes = [];
  if (s.scan && typeof s.scan === 'object' && present(s.scan.sha256)) hashes.push(['scan.sha256', s.scan.sha256]);
  if (present(s.sha256)) hashes.push(['sha256', s.sha256]);
  for (const [field, h] of hashes) {
    if (typeof h !== 'string' || h.toLowerCase() !== row.sha256) {
      throw new Failure(`${row.name}: Bamboo's file ${row.id} has SHA-256 ${cell(h)} (${field}), the local file ${row.sha256}`);
    }
  }
  if (hashes.length > 0) row.hash = 'matches';
  else if (row.hash !== 'matches') row.hash = 'hash not reported';
  const sign = s.sign === undefined || s.sign === null ? {} : s.sign;
  const state = signState(row, s.sign);
  if (present(sign.job_id)) row.job = String(sign.job_id);
  row.reason = state !== 'pending' ? ''
    : sign.pending_reason === 'operator_review' ? 'operator review'
    : sign.pending_reason ? String(sign.pending_reason).replace(/_/g, ' ')
    : 'scan results';
  if (state !== row.state) say(`${row.name}: ${state}${row.reason ? ` (${row.reason})` : ''}${row.job ? `, sign job ${row.job}` : ''}`);
  row.state = state;
  if (FAILED.has(state)) {
    throw new Failure(`${row.name}: Bamboo's sign job ${row.job || '(none)'} for file ${row.id} ended ${state}${sign.error ? `: ${sign.error}` : ''}`);
  }
  if (state === 'none' && row.unclearAsk) {
    throw new Failure(`${row.name}: Bamboo gave no clear answer to the sign request for file ${row.id}, and its status shows no sign job; nothing more was asked in this run: run again`);
  }
}

// A file's sign state from Bamboo's sign object, decided here only. "none"
// (asked for) only when there is no sign object, or one in which no field
// holds a value (a status of none aside). A sign object that shows anything
// (a job id, a time, an error) with its status missing, none or unknown is
// unresolved: a job may exist, so nothing is asked, and the run stops naming
// the file and what Bamboo showed.
function signState(row, sign) {
  if (sign === undefined || sign === null) return 'none';
  const unresolved = what => new Failure(`${row.name}: Bamboo's sign object for file ${row.id} is unresolved: ${what}: nothing was asked; look at it on Bamboo, then run again`);
  if (typeof sign !== 'object' || Array.isArray(sign)) throw unresolved(`it is not an object (${cell(JSON.stringify(sign)).slice(0, 80)})`);
  const status = present(sign.status) ? String(sign.status) : '';
  const shown = Object.keys(sign).filter(k => present(sign[k]) && !(k === 'status' && status === 'none'));
  if (shown.length === 0) return 'none';
  const carries = `it carries ${shown.join(', ')}${present(sign.job_id) ? `, sign job ${cell(sign.job_id)}` : ''}`;
  if (status === '') throw unresolved(`no status (${carries})`);
  if (status === 'none') throw unresolved(`status none (${carries})`);
  if (status !== 'done' && !WAITING.has(status) && !FAILED.has(status)) throw unresolved(`unknown sign state ${cell(status)} (${carries})`);
  return status;
}

function summaryTable(rows, heading) {
  const lines = [`### ${heading}`, '', '| File | Bamboo file id | Sign job | State | Pending reason | SHA-256 |', '|---|---|---|---|---|---|'];
  for (const r of rows) lines.push(`| ${cell(r.name)} | ${cell(r.id)} | ${cell(r.job)} | ${cell(r.state)} | ${cell(r.reason)} | ${cell(r.hash)} |`);
  return lines.join('\n') + '\n\n';
}

// The answer of a request the gate did not send: the wait had ended.
const LATE = Symbol('the wait ended');

// One request to Bamboo's API and every way it can end, sorted here only: a
// single attempt (the client's own retries off, its Authorization header
// kept) within its own time limit, the body read and parsed here. Gives
// { body } for a JSON answer, or { unclear } when there is no usable answer,
// whenever the failure came: no connection, the time limit, a body cut or
// stalled after the headers, a body that is not JSON, 429 or 5xx (the
// request may or may not have reached Bamboo). Any other HTTP status stops
// the run, except a 404 when the caller allows one ({ notFound }).
async function call(client, method, p, timeoutMs, { allowNotFound = false } = {}) {
  let res;
  let text;
  try {
    res = await client.req(method, p, { raw: true, retry: false, signal: AbortSignal.timeout(timeoutMs) });
    text = await res.text();
  } catch (e) {
    const why = e && e.name === 'TimeoutError' ? `no answer within ${timeoutMs / 1000} s`
      : e && e.code === 'network' ? e.message
      : `${(e && e.cause && (e.cause.message || e.cause.code)) || (e && e.message) || e}`;
    return { unclear: res ? `the answer broke off: ${why}` : why };
  }
  if (res.status === 429 || res.status >= 500) return { unclear: `HTTP ${res.status}` };
  if (res.status === 404 && allowNotFound) return { notFound: true };
  let body;
  try { body = JSON.parse(text); } catch { body = undefined; }
  if (!res.ok) {
    const said = body && typeof body === 'object' ? body.message || body.error : text.slice(0, 300);
    throw new Failure(`Bamboo answered ${method} ${p.split('?')[0]} with HTTP ${res.status}${said ? `: ${said}` : ''}`);
  }
  if (body === undefined) return { unclear: 'the answer is not JSON' };
  return { body };
}

// One look at a file's status, through the gate. LATE: not sent (the wait
// ended); null: no usable answer, so the state is not known this time and
// the file keeps the last one seen; else Bamboo's status object.
async function look(ctx, row) {
  const r = await ctx.gate(() => call(ctx.client, 'GET', `/uploads/${row.id}`, ctx.pollMs));
  if (r === LATE) return LATE;
  if (r.unclear) {
    say(`${row.name}: no answer from Bamboo on its status (${r.unclear}); the next look tries again`);
    return null;
  }
  return r.body;
}

// The look at a file by the id an earlier run kept, through the gate, before
// any upload. Gives Bamboo's status when it shows the local file's SHA-256
// (scan.sha256, else a top-level sha256): that id is used and nothing is
// uploaded. Gives a string, why the id is stale, when the status shows no
// hash or another one, or Bamboo has no such file: the file is uploaded.
// No usable answer: looks again each interval while the gate allows, and
// never uploads meanwhile (a new upload of a large file is a new id, never
// signed). LATE: the wait ended first.
async function lookKnown(ctx, row, known) {
  for (;;) {
    const r = await ctx.gate(() => call(ctx.client, 'GET', `/uploads/${known.fileId}`, ctx.pollMs, { allowNotFound: true }));
    if (r === LATE) return LATE;
    if (r.notFound) return `Bamboo has no file ${known.fileId}`;
    if (r.unclear) {
      say(`${row.name}: no answer from Bamboo on file ${known.fileId} (${r.unclear}); looking again, nothing uploaded meanwhile`);
      await sleep(Math.min(ctx.intervalMs, Math.max(0, ctx.deadline - Date.now())));
      continue;
    }
    const s = r.body;
    if (!s || typeof s !== 'object') return `Bamboo's status of file ${known.fileId} is not an object`;
    const h = s.scan && typeof s.scan === 'object' && present(s.scan.sha256) ? s.scan.sha256 : s.sha256;
    if (!present(h)) return `Bamboo's status of file ${known.fileId} reports no hash`;
    if (typeof h !== 'string' || h.toLowerCase() !== row.sha256) return `Bamboo's file ${known.fileId} has SHA-256 ${cell(h)}, the local file ${row.sha256}`;
    return s;
  }
}

// Asks Bamboo to sign one file, through the gate: a single request, never
// repeated in this run. When its outcome is unclear, one look at the status
// (through the gate) says whether the job exists: shown, the run goes on;
// no sign job, the run stops (red) and the next run looks again; no answer
// or the wait ended, the file shows the request as sent with its outcome
// unknown, and the next look (or the next run) reads it.
async function ask(ctx, row) {
  const r = await ctx.gate(() => call(ctx.client, 'POST', `/uploads/${row.id}/sign`, ctx.pollMs));
  if (r === LATE) {
    row.reason = 'not asked yet: the wait ended first';
    return;
  }
  row.asked = true;
  if (!r.unclear) {
    const b = r.body && typeof r.body === 'object' ? r.body : {};
    if (present(b.job_id)) row.job = String(b.job_id);
    row.state = present(b.status) ? String(b.status) : 'queued';
    row.reason = '';
    say(`${row.name}: asked Bamboo to sign it, sign job ${row.job || '(none)'}: ${row.state}`);
    return;
  }
  row.unclearAsk = true;
  row.state = SENT_UNKNOWN;
  row.reason = 'the next run reads it';
  say(`${row.name}: the sign request had no clear answer (${r.unclear}); reading Bamboo's status instead of asking again`);
  const s = await look(ctx, row);
  if (s === LATE || s === null) return;
  takeStatus(row, s);
  say(`${row.name}: Bamboo has the sign request, sign job ${row.job || '(none)'}: ${row.state}`);
}

// A download that has not finished within its time limit is left behind
// (the client's download takes no signal), and the run ends at once (exit 1).
let abandoned = false;

function within(ms, promise, what) {
  let timer;
  const limit = new Promise((_, reject) => {
    timer = setTimeout(() => { abandoned = true; reject(new Failure(`${what} did not finish within ${ms / 1000} s`)); }, ms);
  });
  return Promise.race([promise, limit]).finally(() => clearTimeout(timer));
}

async function sign(argv) {
  const started = Date.now();
  const opts = parseArgs(argv, ['cli', 'record', 'wait-minutes', 'interval-seconds', 'poll-timeout-seconds', 'download-timeout-seconds', 'ids']);
  if (!opts.cli || !opts.record) throw new Usage('sign needs --cli and --record');
  const waitMinutes = number(opts, 'wait-minutes', 45, { min: 0 });
  const intervalSeconds = number(opts, 'interval-seconds', 30, { above: 0 });
  const pollMs = number(opts, 'poll-timeout-seconds', 30, { above: 0 }) * 1000;
  const downloadMs = number(opts, 'download-timeout-seconds', 600, { above: 0 }) * 1000;
  // The wait counts from here, uploads included. Every request to Bamboo
  // starts through this gate: once the wait has ended none starts, whatever
  // answer just came in, and the file keeps the last state the run saw.
  const deadline = started + waitMinutes * 60000;
  const gate = op => (Date.now() >= deadline ? LATE : op());

  const BambooClient = loadClient(path.resolve(opts.cli));
  const apiKey = process.env.BAMBOO_API_KEY || '';
  if (apiKey === '') throw new Failure('BAMBOO_API_KEY is empty: nothing was sent to Bamboo');
  const files = readRecord(opts.record);
  const client = new BambooClient({ apiKey, log: m => say(`  ${m}`) });
  if (typeof client.req !== 'function') throw new Failure('Bamboo\'s client has no req method: nothing was sent to Bamboo');

  const idsFile = opts.ids ? path.resolve(opts.ids) : '';
  const kept = readIds(idsFile);
  const ctx = { client, gate, pollMs, deadline, intervalMs: intervalSeconds * 1000 };
  const rows = files.map(({ key, real }) => ({ key, file: real, name: path.basename(real), id: '', job: '', state: NOT_CHECKED, reason: '', hash: '', asked: false, unclearAsk: false }));
  // The ids are written once the uploads are over (or when the run stops with
  // an error first), whatever comes next: done, waiting or an error.
  let idsKept = !idsFile;
  const keepIds = () => {
    if (idsKept) return;
    idsKept = true;
    if (writeIds(idsFile, kept, rows)) setOutput('ids-written', 'true');
  };
  try {
    for (const row of rows) {
      row.sha256 = await sha256File(row.file);
      let s;
      const known = kept.get(row.key);
      if (known && known.sha256 !== row.sha256) {
        say(`${row.name}: the file id an earlier run kept (${known.fileId}) is for other bytes (${known.sha256}): uploading it`);
      } else if (known) {
        const k = await lookKnown(ctx, row, known);
        if (k === LATE) {
          row.reason = `the wait ended before Bamboo answered on file ${known.fileId}`;
          say(`The wait ended before every file was looked at`);
          break;
        }
        if (typeof k === 'string') {
          say(`${row.name}: ${k}: uploading it`);
        } else {
          row.id = known.fileId;
          s = k;
          say(`${row.name}: file id ${row.id} (kept by an earlier run, the same SHA-256 ${row.sha256}): not uploaded again`);
        }
      }
      if (!row.id) {
        const up = await gate(() => client.upload(row.file));
        if (up === LATE) {
          say(`The wait ended before every file was uploaded`);
          break;
        }
        if (!up || typeof up.id !== 'string' || !FILE_ID.test(up.id)) throw new Failure(`${row.name}: Bamboo's upload answer has no file id`);
        row.id = up.id;
        say(`${row.name}: file id ${row.id}${up.duplicate ? ' (already uploaded)' : ''}, SHA-256 ${row.sha256}`);
        s = await look(ctx, row);
        if (s === LATE) { row.reason = 'the wait ended first'; continue; }
        if (s === null) { row.reason = 'no answer from Bamboo yet'; continue; }
      }
      takeStatus(row, s);
      if (row.state === 'none') await ask(ctx, row);
    }
    for (const r of rows.filter(x => !x.id && !x.reason)) r.reason = 'the wait ended first';
    keepIds();

    for (;;) {
      const open = rows.filter(r => r.id && r.state !== 'done');
      if (open.length === 0 || Date.now() >= deadline) break;
      await sleep(Math.min(intervalSeconds * 1000, Math.max(0, deadline - Date.now())));
      for (const row of open) {
        const s = await look(ctx, row);
        if (s === LATE) break;
        if (s === null) continue;
        takeStatus(row, s);
        if (row.state === 'none' && !row.asked) await ask(ctx, row);
      }
    }
    say(`Sign requests sent: ${rows.filter(r => r.asked).length} of ${rows.length} file(s)`);

    const open = rows.filter(r => r.state !== 'done');
    const minutes = ((Date.now() - started) / 60000).toFixed(1);
    if (open.length > 0) {
      // A file this run never read the status of is "not checked", not "not signed".
      const unchecked = open.filter(r => r.state === NOT_CHECKED).length;
      const waiting = open.length - unchecked;
      const counts = [waiting ? `${waiting} of ${rows.length} file(s) not signed yet` : '', unchecked ? `${unchecked} of ${rows.length} file(s) not checked` : ''].filter(Boolean).join(', ');
      say(`Waiting on Bamboo (bamboodeploy.com) after ${minutes} min: ${open.map(r => `${r.name} ${r.state}${r.reason ? ` (${r.reason})` : ''}`).join(', ')}. Nothing was downloaded.`);
      for (const r of rows) say(`  ${r.name} | file ${r.id || '-'} | sign job ${r.job || '-'} | ${r.state}${r.reason ? ` | ${r.reason}` : ''}`);
      addSummary(summaryTable(rows, `Waiting on Bamboo (bamboodeploy.com): ${counts}, nothing downloaded`));
      setOutput('signed', 'false');
      return;
    }
    // Every file is done: the downloads finish the stage and may start after
    // the wait, each within its own time limit; a failure is exit 1.
    for (const row of rows) {
      let size;
      try {
        size = await within(downloadMs, client.download(row.id, row.file), `${row.name}: the download of the signed copy`);
      } catch (e) {
        throw e instanceof Failure ? e : new Failure(`${row.name}: the download of the signed copy failed: ${e.message}`);
      }
      say(`${row.name}: wrote the signed copy (${size} bytes)`);
    }
    for (const r of rows) say(`  ${r.name} | file ${r.id} | sign job ${r.job || '-'} | ${r.state}`);
    addSummary(summaryTable(rows, `Signed by Bamboo (bamboodeploy.com): ${rows.length} file(s) in ${minutes} min`));
    setOutput('signed', 'true');
  } catch (e) {
    try {
      keepIds();
    } catch (w) {
      sayError(`the file ids were not kept: ${w.message}`);
    }
    addSummary(summaryTable(rows, 'Signing through Bamboo (bamboodeploy.com) stopped with an error'));
    throw e;
  }
}

// ---------- find-state ----------

function requireEnv(name) {
  const v = process.env[name] || '';
  if (v === '') throw new Failure(`${name} is not set`);
  return v;
}

async function gitHub(api, token, p) {
  const delays = [2, 5, 10];
  for (let attempt = 0; ; attempt++) {
    let res;
    try {
      res = await fetch(api + p, {
        headers: {
          Accept: 'application/vnd.github+json',
          Authorization: `Bearer ${token}`,
          'X-GitHub-Api-Version': '2022-11-28',
          'User-Agent': 'infopanel-sign-release',
        },
      });
    } catch (e) {
      if (attempt < delays.length) { say(`GitHub: network error, retrying in ${delays[attempt]}s`); await sleep(delays[attempt] * 1000); continue; }
      throw new Failure(`GitHub ${p.split('?')[0]}: network error: ${(e.cause && e.cause.message) || e.message}`);
    }
    if ((res.status === 429 || res.status >= 500) && attempt < delays.length) {
      await res.body?.cancel().catch(() => {});
      say(`GitHub: HTTP ${res.status}, retrying in ${delays[attempt]}s`);
      await sleep(delays[attempt] * 1000);
      continue;
    }
    const text = await res.text();
    if (!res.ok) throw new Failure(`GitHub ${p.split('?')[0]}: HTTP ${res.status}`);
    try { return JSON.parse(text); } catch { throw new Failure(`GitHub ${p.split('?')[0]}: the answer is not JSON`); }
  }
}

const MAX_PAGES = 10;

// One rule for a complete list from GitHub, read page by page: every page's
// total_count a number and its list an array, the count the same on every
// page, and the items read equal to it. Anything else (an answer without its
// list or count, a short page below the count, a count that changes, more
// items than counted, or the ten-page cap reached first) is an error, never
// "nothing carried".
async function listAll(api, token, p, field, what) {
  const items = [];
  let total;
  for (let page = 1; page <= MAX_PAGES; page++) {
    const body = await gitHub(api, token, `${p}&per_page=100&page=${page}`);
    if (!body || typeof body !== 'object' || !Array.isArray(body[field]) || typeof body.total_count !== 'number') {
      throw new Failure(`GitHub's answer for ${what} has no ${field} list or total_count: nothing can be told from it`);
    }
    if (total === undefined) total = body.total_count;
    else if (body.total_count !== total) throw new Failure(`GitHub's count of ${what} changed between pages (${total}, then ${body.total_count}): the list read is incomplete`);
    items.push(...body[field]);
    if (items.length === total) return items;
    if (items.length > total) throw new Failure(`GitHub listed ${items.length} entries of ${what} but counted ${total}: the list read is incomplete`);
    if (body[field].length < 100) throw new Failure(`GitHub listed ${items.length} of the ${total} entries of ${what} it counted: the list read is incomplete`);
  }
  throw new Failure(`GitHub counts ${total} entries of ${what}, more than ${MAX_PAGES} pages hold: the list read is incomplete`);
}

async function findState(argv) {
  const opts = parseArgs(argv, ['name', 'workflow'], ['newest']);
  if (!opts.name) throw new Usage('find-state needs --name');
  const name = opts.name;
  const newest = opts.newest === true;
  const workflow = opts.workflow || DEFAULT_WORKFLOW;
  const token = requireEnv('GH_TOKEN');
  const api = (process.env.GITHUB_API_URL || 'https://api.github.com').replace(/\/+$/, '');
  const repo = requireEnv('GITHUB_REPOSITORY');
  const sha = requireEnv('GITHUB_SHA');
  const ref = requireEnv('GITHUB_REF_NAME');
  if (!/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repo)) throw new Failure(`GITHUB_REPOSITORY is not owner/name: ${repo}`);
  if (!/^[0-9a-f]{40}$/.test(sha)) throw new Failure(`GITHUB_SHA is not a commit: ${sha}`);
  say(`Looking for artifact ${name}: runs of ${workflow} in ${repo} on ${ref} at ${sha}, push or manual, ${newest ? 'newest' : 'oldest'} first`);

  // An incomplete list is an error: a run left out could hold the files.
  const runs = await listAll(api, token, `/repos/${repo}/actions/runs?head_sha=${sha}`, 'workflow_runs', `the runs of commit ${sha}`);

  const leftBecause = r => {
    if (r.path !== workflow) return `another workflow (${r.path})`;
    if (r.head_branch !== ref) return `another ref (${r.head_branch})`;
    if (r.head_sha !== sha) return `another commit (${r.head_sha})`;
    if (r.event !== 'push' && r.event !== 'workflow_dispatch') return `event ${r.event}`;
    if (!r.head_repository || r.head_repository.full_name !== repo) return `head repository ${r.head_repository && r.head_repository.full_name}`;
    if (!r.repository || r.repository.full_name !== repo) return `repository ${r.repository && r.repository.full_name}`;
    return '';
  };
  const kept = [];
  for (const r of runs) {
    const why = leftBecause(r);
    say(`run ${r.id} (${r.event}, ${r.head_branch}, ${r.created_at}): ${why ? `left, ${why}` : 'kept'}`);
    if (!why) kept.push(r);
  }
  kept.sort((a, b) => (a.created_at < b.created_at ? -1 : a.created_at > b.created_at ? 1 : a.id - b.id));
  if (newest) kept.reverse();

  let found = '';
  for (const r of kept) {
    const list = await listAll(api, token, `/repos/${repo}/actions/runs/${r.id}/artifacts?name=${encodeURIComponent(name)}`, 'artifacts', `run ${r.id}'s artifacts`);
    const hit = list.find(a => a && a.name === name && a.expired === false && (!a.workflow_run || a.workflow_run.id === r.id));
    if (hit) {
      say(`run ${r.id}: holds ${name} (artifact ${hit.id}, created ${hit.created_at || '?'}): taken`);
      found = String(r.id);
      break;
    }
    say(`run ${r.id}: no unexpired ${name}`);
  }
  if (!found) say(`No run holds ${name}: nothing carried`);
  setOutput('run-id', found);
}

// ---------- main ----------

const USAGE = 'usage: sign-release.cjs sign --cli <folder> --record <record.json> [--wait-minutes 45] [--interval-seconds 30]\n'
  + '         [--poll-timeout-seconds 30] [--download-timeout-seconds 600] [--ids <file ids.json>]\n'
  + '       sign-release.cjs find-state --name <artifact name> [--newest] [--workflow .github/workflows/dotnet-desktop.yml]';

// An error from outside the commands' own handling is masked like the rest.
for (const event of ['uncaughtException', 'unhandledRejection']) {
  process.on(event, e => {
    sayError(`unexpected: ${(e && e.message) || e}`);
    exitNow(1);
  });
}

(async () => {
  const [cmd, ...rest] = process.argv.slice(2);
  try {
    if (cmd === 'sign') await sign(rest);
    else if (cmd === 'find-state') await findState(rest);
    else throw new Usage(cmd ? 'unknown command' : 'no command');
    process.exitCode = 0;
  } catch (e) {
    if (e instanceof Usage) {
      sayError(e.message);
      process.stderr.write(USAGE + '\n');
      process.exitCode = 2;
    } else {
      sayError(e instanceof Failure ? e.message : `${e.code ? e.code + ': ' : ''}${e.message}`);
      process.exitCode = 1;
    }
  }
  if (abandoned) exitNow(process.exitCode);
})();
