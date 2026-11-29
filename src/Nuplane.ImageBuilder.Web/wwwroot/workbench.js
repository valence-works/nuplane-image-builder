const element = id => document.getElementById(id);
const storageKey = 'nuplane-workbench-v1';
const blankShells = JSON.stringify({ CShells: { Shells: {} } }, null, 2);
const sourceNames = { nuget: 'NuGet.org', custom: 'Connected feed', upload: 'Uploaded', example: 'Example package' };
const phases = {
  draft: 'Draft', planning: 'Resolving', planned: 'Ready to build', building: 'Building',
  verifying: 'Verifying', complete: 'Verified', cancelled: 'Cancelled', failed: 'Needs attention'
};
const editableIds = ['base-image', 'platform', 'pull-base', 'output-tag', 'feed', 'shells'];
const activePhases = new Set(['planning', 'building', 'verifying']);

let saved = {};
try {
  saved = JSON.parse(localStorage.getItem(storageKey) || '{}');
} catch {
  // A fresh workspace still works when storage is unavailable.
}
const workspace = saved.workspace || crypto.randomUUID();
let draft = saved.draft || readEmptyDraft();
let job = null;
let jobInfo = saved.jobInfo || null;
let previewJob = saved.previewJob || null;
let uploads = [];
let searchRows = [];
let searchRevision = 0;
let pending = false;
let polling = 0;

function readEmptyDraft() {
  return {
    baseImage: 'nuplane-workbench/cshells-host:local',
    platform: '',
    pullBaseImage: false,
    imageTag: 'nuplane-workbench/my-profile:local',
    shells: blankShells,
    feed: '',
    packages: [],
    example: false
  };
}

function save() {
  try {
    localStorage.setItem(storageKey, JSON.stringify({ workspace, draft, jobInfo, previewJob }));
  } catch {
    // The current build can still be reviewed and exported.
  }
}

async function api(path, options = {}) {
  const { json, headers, ...request } = options;
  const response = await fetch('/api' + path, {
    ...request,
    headers: { 'X-Nuplane-Workbench': '1', ...(json ? { 'Content-Type': 'application/json' } : {}), ...headers },
    body: json ? JSON.stringify(json) : request.body
  });
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    throw new Error(body?.error || (response.status === 404 ? 'This build is no longer in the workbench.' : 'Request failed (' + response.status + ').'));
  }
  return response;
}

async function get(path, options) {
  return (await api(path, options)).json();
}

function node(tag, value, className) {
  const result = document.createElement(tag);
  if (value !== undefined)
    result.textContent = value;
  if (className)
    result.className = className;
  return result;
}

function button(label, action) {
  const result = node('button', label, 'secondary');
  result.type = 'button';
  result.addEventListener('click', action);
  return result;
}

function message(id, text, error = false) {
  const target = element(id);
  target.textContent = text;
  target.classList.toggle('error', error);
}

function syncFields() {
  element('base-image').value = draft.baseImage;
  element('platform').value = draft.platform || '';
  element('pull-base').checked = draft.pullBaseImage;
  element('output-tag').value = draft.imageTag;
  element('feed').value = draft.feed || '';
  element('shells').value = draft.shells;
}

function updateDraft() {
  draft = {
    ...draft,
    baseImage: element('base-image').value.trim(),
    platform: element('platform').value,
    pullBaseImage: element('pull-base').checked,
    imageTag: element('output-tag').value.trim(),
    feed: element('feed').value.trim(),
    shells: element('shells').value
  };
  save();
  render();
}

function signature() {
  return JSON.stringify(draft);
}

function canRunHello(shells) {
  try {
    return JSON.parse(shells).CShells?.Shells?.default?.Features?.Hello === true;
  } catch {
    return false;
  }
}

function row(title, detail, controls) {
  const line = node('div', undefined, 'package-row');
  const text = node('div');
  text.append(node('strong', title), node('small', detail));
  line.append(text);
  if (controls)
    line.append(controls);
  return line;
}

function addPackage(packageEntry) {
  updateDraft();
  if (!/^[a-z0-9][a-z0-9._-]{0,99}$/i.test(packageEntry.id) ||
      !/^[0-9]+(\.[0-9]+){1,3}(-[a-z0-9.-]+)?$/i.test(packageEntry.version)) {
    message('source-status', 'Enter a package ID and exact version.', true);
    return;
  }
  if (packageEntry.source === 'custom' && !draft.feed) {
    message('source-status', 'Connect a feed before adding a package from that source.', true);
    return;
  }
  const id = packageEntry.id.toLowerCase();
  const existing = draft.packages.findIndex(entry => entry.id.toLowerCase() === id);
  if (existing < 0) {
    draft.packages = [...draft.packages, packageEntry];
  } else {
    draft.packages = draft.packages.map((entry, index) => index === existing ? packageEntry : entry);
  }
  save();
  render();
  message('source-status', 'Added ' + packageEntry.id + ' ' + packageEntry.version + '.');
}

function renderPackages() {
  const packages = element('packages');
  packages.replaceChildren();
  if (!draft.packages.length) {
    packages.append(node('p', 'No packages selected. You can build the base as-is.', 'hint'));
  } else {
    for (const [index, entry] of draft.packages.entries()) {
      const remove = button('Remove', () => {
        draft.packages = draft.packages.filter((_, entryIndex) => entryIndex !== index);
        save();
        render();
      });
      remove.setAttribute('aria-label', 'Remove ' + entry.id);
      packages.append(row(entry.id, entry.version + ' · ' + sourceNames[entry.source], remove));
    }
  }
}

function renderSearch() {
  const target = element('search-results');
  target.replaceChildren();
  for (const result of searchRows) {
    const controls = node('div', undefined, 'row-actions');
    const versions = node('select');
    versions.setAttribute('aria-label', 'Version for ' + result.id);
    for (const version of result.versions)
      versions.append(new Option(version, version));
    const add = button('Add', () => addPackage({ id: result.id, version: versions.value, source: result.source }));
    add.setAttribute('aria-label', 'Add ' + result.id);
    controls.append(versions, add);
    target.append(row(result.id, sourceNames[result.source], controls));
  }
}

function renderUploads() {
  const target = element('uploads');
  target.replaceChildren();
  for (const entry of uploads) {
    const add = button('Add', () => addPackage(entry));
    add.setAttribute('aria-label', 'Add uploaded ' + entry.id);
    const detail = entry.dependencies?.length
      ? entry.version + ' · Uploaded · Needs ' + entry.dependencies.join(', ')
      : entry.version + ' · Uploaded';
    target.append(row(entry.id, detail, add));
  }
}

function shellConfig() {
  try {
    const settings = JSON.parse(draft.shells);
    const shells = settings?.CShells?.Shells;
    if (!shells || Array.isArray(shells) || typeof shells !== 'object')
      return null;
    return { settings, shells };
  } catch {
    return null;
  }
}

function saveShellConfig(settings) {
  element('shells').value = JSON.stringify(settings, null, 2);
  updateDraft();
}

function renderFeatures() {
  const target = element('feature-list');
  target.replaceChildren();
  const config = shellConfig();
  if (!config)
    return;
  for (const [shellName, shell] of Object.entries(config.shells)) {
    for (const [id, value] of Object.entries(shell?.Features || {})) {
      const control = typeof value === 'boolean'
        ? button(value ? 'Disable' : 'Enable', () => {
          shell.Features[id] = !value;
          saveShellConfig(config.settings);
        })
        : undefined;
      control?.setAttribute('aria-label', (value ? 'Disable ' : 'Enable ') + id + ' in ' + shellName);
      const status = value === false ? 'Disabled' : value === true ? 'Enabled' : 'Configured in JSON';
      target.append(row(id, shellName + ' · ' + status, control));
    }
  }
}

element('feature-add').addEventListener('click', () => {
  const config = shellConfig();
  if (!config) {
    message('feature-status', 'Fix the shell settings JSON before adding a feature.', true);
    return;
  }
  const name = element('feature-shell').value.trim();
  const id = element('feature-id').value.trim();
  const prefix = element('feature-path').value.trim().replace(/^\/+|\/+$/g, '');
  const validName = /^[a-z0-9][a-z0-9._-]{0,99}$/i;
  if (!validName.test(name) || !validName.test(id) || (prefix && !validName.test(prefix))) {
    message('feature-status', 'Enter a shell name and feature ID. A URL prefix is optional and uses one path segment.', true);
    return;
  }
  const current = Object.hasOwn(config.shells, name) ? config.shells[name] : {};
  if (!current || Array.isArray(current) || typeof current !== 'object' ||
      (current.Features && (Array.isArray(current.Features) || typeof current.Features !== 'object'))) {
    message('feature-status', 'Edit this shell in the JSON editor to keep its existing settings.', true);
    return;
  }
  const features = current.Features || {};
  const existing = Object.keys(features).find(key => key.toLowerCase() === id.toLowerCase());
  const feature = existing && features[existing] !== false ? features[existing] : true;
  const shell = { ...current, Features: { ...features, [existing || id]: feature } };
  if (prefix)
    shell.Configuration = { ...current.Configuration, WebRouting: { ...current.Configuration?.WebRouting, Path: prefix } };
  config.settings.CShells.Shells = { ...config.shells, [name]: shell };
  saveShellConfig(config.settings);
  element('feature-id').value = '';
  message('feature-status', 'Added ' + id + ' to ' + name + '.');
});

function manifestItem(label, detail, code = false) {
  const result = node('div', undefined, 'manifest-item');
  result.append(node('strong', label), node(code ? 'code' : 'p', detail, code ? undefined : 'hint'));
  return result;
}

function renderManifest(current, stale) {
  const target = element('manifest-body');
  const plan = stale ? null : current?.plan;
  target.replaceChildren(
    manifestItem('Base image', draft.baseImage || 'Choose a base image', true),
    manifestItem('Target platform', plan?.platform || draft.platform || 'Docker default')
  );
  if (plan?.baseImageDigest)
    target.append(manifestItem('Locked digest', plan.baseImageDigest, true));
  else if (plan?.baseImageId)
    target.append(manifestItem('Locked local base', plan.baseImageId, true));

  const selection = manifestItem('Selected packages', draft.packages.length ? draft.packages.length + ' direct' : 'No added packages');
  for (const entry of draft.packages)
    selection.append(row(entry.id, entry.version + ' · ' + sourceNames[entry.source]));
  target.append(selection);

  if (plan) {
    const count = plan.packages.length;
    const resolved = manifestItem('Resolved cargo', count + (count === 1 ? ' archive' : ' archives') + ' to bake into the image.');
    if (count) {
      const list = node('details');
      list.append(node('summary', 'View exact packages'));
      for (const entry of plan.packages)
        list.append(row(entry.id, entry.version));
      resolved.append(list);
    }
    target.append(resolved);
  }
  const settings = manifestItem('Shell settings', draft.example
    ? (canRunHello(draft.shells) ? 'Hello feature enabled' : 'Hello feature disabled')
    : 'CShells settings are included with the image.');
  if (!draft.example) {
    for (const [shellName, shell] of Object.entries(shellConfig()?.shells || {})) {
      const features = Object.entries(shell?.Features || {}).filter(([, value]) => value !== false).map(([id]) => id);
      if (features.length)
        settings.append(row(shellName, features.join(', ')));
    }
  }
  target.append(settings);
}

function renderCargo(state) {
  const target = element('cargo');
  if (target.dataset.imageId === (state?.image?.imageId || ''))
    return;
  target.dataset.imageId = state?.image?.imageId || '';
  target.replaceChildren();
  element('cargo-status').textContent = state?.image ? state.image.platform : 'No image yet';
  if (!state?.cargo) {
    target.append(node('p', 'Build an image to inspect the packages and shell settings inside it.', 'hint'));
    return;
  }
  const details = node('div');
  details.append(node('strong', state.image.image), node('p', state.image.imageId, 'hint'));
  const packages = node('details');
  packages.append(node('summary', state.cargo.packages.length + ' baked package archives'));
  for (const entry of state.cargo.packages)
    packages.append(row(entry.id, entry.version));
  const shell = node('details');
  shell.append(node('summary', 'View baked shell settings'), node('pre', state.cargo.shells));
  target.append(details, packages, shell);
}

function renderPreview() {
  const runnable = job?.phase === 'complete' && jobInfo?.example && canRunHello(job.cargo?.shells);
  const existing = previewJob?.url;
  element('preview-actions').hidden = !runnable && !existing;
  element('run-example').hidden = !runnable || !!existing;
  element('stop-example').hidden = !existing;
  element('preview-link').hidden = !existing;
  if (existing)
    element('preview-link').href = existing;
}

function render() {
  const active = pending || activePhases.has(job?.phase);
  const stale = !!jobInfo && jobInfo.signature !== signature();
  const phase = stale && !active ? 'draft' : (job?.phase || 'draft');
  element('phase').textContent = phases[phase];
  element('log-status').textContent = job ? phases[job.phase] : 'Waiting for a plan';
  element('profile-fields').disabled = active;
  element('try-example').disabled = active;
  element('new-profile').disabled = active;
  element('plan').disabled = active;
  element('plan').hidden = !stale && job?.phase === 'planned';
  element('plan').className = phase === 'complete' ? 'secondary' : 'primary';
  element('plan').textContent = phase === 'complete' ? 'Resolve again' : 'Resolve build plan →';
  element('build').hidden = stale || job?.phase !== 'planned';
  element('build').disabled = pending;
  element('view-cargo').hidden = phase !== 'complete';
  element('cancel').hidden = !activePhases.has(job?.phase);
  element('export').hidden = stale || !job?.plan;
  element('hello-note').hidden = !draft.example;
  element('custom-features').hidden = draft.example;
  element('hello-feature').checked = canRunHello(draft.shells);
  element('workspace-note').textContent = draft.example
    ? 'The Hello package and its shell settings are ready to try.'
    : 'Choose a base, pack your packages, and review the build plan.';
  const step = phase === 'draft' ? 'pack' : phase === 'planned' || phase === 'planning' ? 'plan'
    : phase === 'complete' ? 'cargo' : 'build';
  for (const name of ['pack', 'plan', 'build', 'cargo']) {
    if (name === step)
      element('step-' + name).setAttribute('aria-current', 'step');
    else
      element('step-' + name).removeAttribute('aria-current');
  }
  renderPackages();
  renderFeatures();
  renderManifest(job, stale);
  renderCargo(job);
  renderPreview();

  const log = element('logs');
  const logs = job?.logs.join('\n') || 'Resolve a build plan to see package resolution and Docker output here.';
  if (logs !== log.textContent) {
    const follow = log.scrollHeight - log.clientHeight - log.scrollTop < 32;
    log.textContent = logs;
    if (follow)
      log.scrollTop = log.scrollHeight;
  }
}

function adopt(state) {
  job = state;
  if (state.preview)
    previewJob = { id: state.id, url: state.preview };
  save();
  render();
  if (job.error)
    message('job-status', job.error + ' See Build logs for details.', true);
  else if (job.phase === 'complete')
    message('job-status', 'Image verified with networking disabled.');
  else if (job.phase === 'cancelled')
    message('job-status', 'Build cancelled.');
}

async function watch(id) {
  const sequence = ++polling;
  try {
    while (sequence === polling) {
      const state = await get('/jobs/' + id);
      if (sequence !== polling)
        return;
      adopt(state);
      if (!activePhases.has(state.phase))
        return;
      await new Promise(resolve => setTimeout(resolve, 600));
    }
  } catch (error) {
    if (sequence === polling) {
      message('job-status', error.message, true);
      job = null;
      jobInfo = null;
      save();
      render();
    }
  }
}

function focusWorkspace() {
  element('workbench-title').focus({ preventScroll: true });
  element('workspace').scrollIntoView({ block: 'start' });
}

element('view-cargo').addEventListener('click', () => {
  element('cargo-title').focus({ preventScroll: true });
  element('cargo-title').scrollIntoView({ block: 'start' });
});

for (const id of editableIds)
  element(id).addEventListener('input', updateDraft);

element('try-example').addEventListener('click', async () => {
  try {
    draft = await get('/example');
    syncFields();
    save();
    render();
    message('job-status', '');
    if (!previewJob)
      message('run-status', '');
    focusWorkspace();
  } catch (error) {
    message('job-status', error.message, true);
    focusWorkspace();
  }
});

element('new-profile').addEventListener('click', () => {
  draft = readEmptyDraft();
  syncFields();
  save();
  render();
  message('job-status', '');
  if (!previewJob)
    message('run-status', '');
  focusWorkspace();
});

element('hello-feature').addEventListener('change', event => {
  try {
    const shell = JSON.parse(draft.shells);
    shell.CShells.Shells.default.Features.Hello = event.currentTarget.checked;
    element('shells').value = JSON.stringify(shell, null, 2);
    updateDraft();
  } catch {
    message('job-status', 'Restore the example or fix its shell settings JSON.', true);
  }
});

async function search() {
  const revision = ++searchRevision;
  const control = element('search');
  const params = new URLSearchParams({ query: element('query').value.trim() });
  if (element('search-source').value === 'custom') {
    if (!draft.feed) {
      message('source-status', 'Connect a feed to search it.', true);
      return;
    }
    params.set('feed', draft.feed);
  }
  control.disabled = true;
  message('source-status', 'Searching package metadata…');
  try {
    const rows = await get('/sources/search?' + params);
    if (searchRevision !== revision)
      return;
    searchRows = rows;
    renderSearch();
    message('source-status', searchRows.length ? 'Choose a version to add.' : 'No matching packages.');
  } catch (error) {
    if (searchRevision !== revision)
      return;
    searchRows = [];
    renderSearch();
    message('source-status', error.message, true);
  } finally {
    control.disabled = false;
  }
}

function clearSearch() {
  searchRevision++;
  searchRows = [];
  renderSearch();
  message('source-status', '');
}

element('search-source').addEventListener('change', clearSearch);
element('feed').addEventListener('input', () => {
  if (element('search-source').value === 'custom')
    clearSearch();
});
element('search').addEventListener('click', search);
element('query').addEventListener('keydown', event => {
  if (event.key === 'Enter') {
    event.preventDefault();
    if (!element('search').disabled)
      void search();
  }
});
element('manual-add').addEventListener('click', () => addPackage({
  id: element('manual-id').value.trim(), version: element('manual-version').value.trim(),
  source: element('manual-source').value
}));

async function upload(files) {
  const errors = [];
  for (const file of files) {
    message('source-status', 'Reading ' + file.name + '…');
    const body = new FormData();
    body.append('package', file);
    try {
      const entry = await get('/workspaces/' + workspace + '/uploads', { method: 'POST', body });
      uploads = [...uploads.filter(row => row.id !== entry.id || row.version !== entry.version), entry];
      addPackage(entry);
    } catch (error) {
      errors.push(file.name + ' — ' + error.message);
    }
  }
  renderUploads();
  if (errors.length)
    message('source-status', errors.join(' '), true);
}

element('choose-files').addEventListener('click', () => element('archive').click());
element('archive').addEventListener('change', event => {
  void upload(Array.from(event.currentTarget.files));
  event.currentTarget.value = '';
});
for (const type of ['dragenter', 'dragover']) {
  element('drop-zone').addEventListener(type, event => {
    event.preventDefault();
    if (!element('profile-fields').disabled)
      element('drop-zone').classList.add('dragging');
  });
}
element('drop-zone').addEventListener('dragleave', () => element('drop-zone').classList.remove('dragging'));
element('drop-zone').addEventListener('drop', event => {
  event.preventDefault();
  element('drop-zone').classList.remove('dragging');
  if (!element('profile-fields').disabled)
    void upload(Array.from(event.dataTransfer.files));
});

element('profile-form').addEventListener('submit', async event => {
  event.preventDefault();
  if (pending || activePhases.has(job?.phase))
    return;
  updateDraft();
  const submitted = signature();
  pending = true;
  message('job-status', '');
  render();
  try {
    const state = await get('/workspaces/' + workspace + '/plan', { method: 'POST', json: draft });
    jobInfo = { id: state.id, signature: submitted, example: draft.example };
    adopt(state);
    void watch(state.id);
  } catch (error) {
    message('job-status', error.message, true);
  } finally {
    pending = false;
    render();
  }
});

element('build').addEventListener('click', async () => {
  if (pending || jobInfo?.signature !== signature() || job?.phase !== 'planned')
    return;
  pending = true;
  message('job-status', '');
  render();
  try {
    const state = await get('/jobs/' + job.id + '/build', { method: 'POST' });
    adopt(state);
    void watch(state.id);
  } catch (error) {
    message('job-status', error.message, true);
  } finally {
    pending = false;
    render();
  }
});

element('cancel').addEventListener('click', async () => {
  try {
    await get('/jobs/' + job.id + '/cancel', { method: 'POST' });
  } catch (error) {
    message('job-status', error.message, true);
  }
});

element('export').addEventListener('click', async () => {
  try {
    const response = await api('/jobs/' + job.id + '/export');
    const url = URL.createObjectURL(await response.blob());
    const link = node('a');
    link.href = url;
    link.download = 'nuplane-profile.zip';
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 2000);
  } catch (error) {
    message('job-status', error.message, true);
  }
});

element('run-example').addEventListener('click', async () => {
  const runButton = element('run-example');
  runButton.disabled = true;
  message('run-status', 'Starting the example on a local port…');
  try {
    const state = await get('/jobs/' + job.id + '/run', { method: 'POST' });
    previewJob = { id: state.id, url: state.preview };
    save();
    renderPreview();
    message('run-status', 'The Hello endpoint is ready.');
    element('preview-link').focus();
  } catch (error) {
    message('run-status', error.message, true);
  } finally {
    runButton.disabled = false;
  }
});

element('stop-example').addEventListener('click', async () => {
  const stopButton = element('stop-example');
  stopButton.disabled = true;
  try {
    await get('/jobs/' + previewJob.id + '/stop', { method: 'POST' });
    previewJob = null;
    save();
    renderPreview();
    message('run-status', 'Example stopped.');
  } catch (error) {
    message('run-status', error.message, true);
  } finally {
    stopButton.disabled = false;
  }
});

syncFields();
render();
if (jobInfo)
  void watch(jobInfo.id);
if (previewJob) {
  get('/jobs/' + previewJob.id).then(state => {
    if (!state.preview)
      previewJob = null;
  }).catch(() => {
    previewJob = null;
  }).finally(() => {
    save();
    renderPreview();
  });
}
get('/workspaces/' + workspace + '/uploads').then(results => {
  uploads = results;
  renderUploads();
}).catch(error => message('source-status', error.message, true));
