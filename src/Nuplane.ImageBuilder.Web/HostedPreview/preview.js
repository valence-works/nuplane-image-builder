const element = id => document.getElementById(id);
const enabled = element('hello-feature');
const labels = { pack: 'Draft', plan: 'Plan resolved', build: 'Replaying', cargo: 'Verified in recorded build' };
let recording;
let step = 'pack';

function node(tag, text, className) {
  const item = document.createElement(tag);
  if (text !== undefined)
    item.textContent = text;
  if (className)
    item.className = className;
  return item;
}

function current() {
  return enabled.checked ? recording.enabled : recording.disabled;
}

function item(label, detail, code = false) {
  const wrapper = node('div', undefined, 'manifest-item');
  wrapper.append(node('strong', label), node(code ? 'code' : 'p', detail, code ? undefined : 'hint'));
  return wrapper;
}

function packages(rows, label) {
  const details = node('details');
  details.append(node('summary', label));
  for (const { id, version } of rows) {
    const row = node('div', undefined, 'package-row');
    const text = node('div');
    text.append(node('strong', id), node('small', version));
    row.append(text);
    details.append(row);
  }
  return details;
}

function render(next) {
  step = next;
  const result = current();
  for (const name of Object.keys(labels)) {
    if (name === step)
      element('step-' + name).setAttribute('aria-current', 'step');
    else
      element('step-' + name).removeAttribute('aria-current');
  }
  enabled.disabled = step === 'build';
  element('phase').textContent = labels[step];
  element('shells').textContent = result.cargo.shells;
  element('plan').disabled = false;
  element('plan').hidden = step !== 'pack';
  element('build').hidden = step !== 'plan';
  element('view-cargo').hidden = step !== 'cargo';
  element('download').hidden = step !== 'plan' && step !== 'cargo';
  element('download').href = result.download;
  element('job-status').textContent = {
    pack: '',
    plan: 'Review the captured package resolution and shell settings.',
    build: 'Replaying a real Docker build and its offline health check.',
    cargo: 'The recorded image passed its health check with networking disabled.'
  }[step];

  const manifest = element('manifest-body');
  manifest.replaceChildren(item('Base image', 'Stock CShells Host'),
    item('Selected package', recording.sample.id + ' · ' + recording.sample.version),
    item('Shell settings', enabled.checked ? 'Hello feature enabled' : 'Hello feature disabled'));
  if (step !== 'pack') {
    manifest.append(item('Recorded platform', result.plan.platform), item('Locked base image', result.plan.baseImageId, true));
    const resolved = item('Resolved cargo', result.plan.packages.length + ' package archives');
    resolved.append(packages(result.plan.packages, 'View exact packages'));
    manifest.append(resolved);
  }

  const cargo = element('cargo');
  element('endpoint-actions').hidden = step !== 'cargo';
  element('endpoint').hidden = true;
  element('cargo-status').textContent = step === 'cargo' ? result.plan.platform : 'Waiting for build replay';
  if (step === 'cargo') {
    const shells = node('details');
    shells.append(node('summary', 'View baked shell settings'), node('pre', result.cargo.shells));
    cargo.replaceChildren(node('strong', 'Recorded image'), node('p', result.imageId, 'hint'),
      packages(result.cargo.packages, result.cargo.packages.length + ' baked package archives'), shells);
  } else {
    cargo.replaceChildren(node('p', 'Replay the build to inspect the packages and settings from the recorded image.', 'hint'));
  }
}

function reset() {
  element('logs').textContent = 'Resolve a plan to begin the walkthrough.';
  render('pack');
}

function focusSection(id) {
  const heading = element(id);
  heading.focus({ preventScroll: true });
  heading.scrollIntoView({ block: 'start' });
}

element('try-example').addEventListener('click', event => {
  event.preventDefault();
  focusSection('workbench-title');
});
enabled.addEventListener('change', reset);
element('plan').addEventListener('click', () => {
  render('plan');
  element('logs').textContent = current().logs[0];
  element('build').focus();
});
element('build').addEventListener('click', async () => {
  render('build');
  const log = element('logs');
  element('job-status').focus();
  for (const line of current().logs.slice(1)) {
    await new Promise(resolve => setTimeout(resolve, 390));
    log.textContent += '\n' + line;
    log.scrollTop = log.scrollHeight;
  }
  render('cargo');
  element('view-cargo').focus();
});
element('view-cargo').addEventListener('click', () => focusSection('cargo-title'));
element('show-endpoint').addEventListener('click', () => {
  const result = current().endpoint;
  const endpoint = element('endpoint');
  endpoint.replaceChildren(node('strong', 'Recorded endpoint response'),
    node('code', 'GET /demo/hello · HTTP ' + result.status));
  endpoint.append(node('p', result.body || 'The Hello route is unavailable with the feature disabled.', 'hint'));
  endpoint.hidden = false;
  endpoint.scrollIntoView({ block: 'nearest' });
});

try {
  const response = await fetch('preview-data.json');
  if (!response.ok)
    throw new Error('Preview recording unavailable.');
  recording = await response.json();
  element('sample-id').textContent = recording.sample.id;
  element('sample-version').textContent = recording.sample.version;
  reset();
} catch {
  element('job-status').textContent = 'The recorded example could not load. Reload the page to try again.';
  element('job-status').classList.add('error');
}
