import assert from 'node:assert/strict';
import {chromium} from 'playwright';

const base = process.env.INVENTORY_TEST_URL ?? 'http://127.0.0.1:5187';
const browser = await chromium.launch({channel: 'msedge', headless: true});
// This scenario uses an isolated demo with null apex SPF and explicit mfrom/pass evidence,
// whose receiver row reports SPF fail (alignment) and DKIM pass.
const domain = 'shop.aurora-retail.example';
const errors = [];
try {
  const page = await browser.newPage({viewport: {width: 1366, height: 1000}});
  page.on('pageerror', error => errors.push(error.message));
  await page.request.post(`${base}/demo/sign-in/admin`);
  const open = async () => {
    await page.goto(`${base}/domains/${domain}`);
    await page.getByRole('button', {name: 'Edit mail expectations', exact: true}).waitFor();
    await page.waitForFunction(() => [...document.querySelectorAll('button')]
      .some(button => button.textContent.trim() === 'Edit mail expectations' && !button.disabled));
  };
  await open();
  const routes = page.locator('[data-return-paths]');
  const route = routes.locator(':scope > .mud-paper').filter({hasText: `mailer.${domain}`});
  await route.waitFor();
  const evidence = await route.innerText();
  assert.match(evidence, /raw SPF passed: [1-9][0-9]*; aligned SPF: 0; aligned DKIM: [1-9][0-9]*; DMARC failed: 0/);
  assert(evidence.includes('SPF passes without alignment'));
  await page.getByText('Null SPF (at this name)', {exact: true}).waitFor();

  const noSending = () => page.getByRole('checkbox', {name: 'This domain must not send mail', exact: true});
  const noReceiving = () => page.getByRole('checkbox', {name: 'This domain must not receive mail (requires null MX)', exact: true});
  const reporting = () => page.getByRole('checkbox', {name: 'Require a DMARC reporting destination to dotMARC', exact: true});
  const regular = () => page.getByRole('checkbox', {name: 'Expect regular DMARC reports', exact: true});
  const save = async () => {
    await page.getByRole('button', {name: 'Save mail expectations', exact: true}).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByText('Save mail expectations?', {exact: true}).waitFor();
    await Promise.all([
      page.waitForEvent('load'),
      dialog.getByRole('button', {name: 'Save expectations', exact: true}).click(),
    ]);
    await open();
  };

  await page.getByRole('button', {name: 'Edit mail expectations', exact: true}).click();
  assert.equal(await noSending().isChecked(), false, 'Null apex SPF must not imply no-sending intent');
  await page.getByRole('button', {name: 'No receiving', exact: true}).click();
  await noReceiving().and(page.locator(':checked')).waitFor();
  assert(await noReceiving().isChecked());
  assert.equal(await noSending().isChecked(), false);
  assert(await reporting().isChecked());
  assert(await regular().isChecked());
  await save();
  await page.getByText(/Sending: not prohibited\. Receiving: prohibited\. Regular reports: expected/).waitFor();

  await page.getByRole('button', {name: 'Edit mail expectations', exact: true}).click();
  await page.getByRole('button', {name: 'No sending', exact: true}).click();
  await noSending().and(page.locator(':checked')).waitFor();
  assert(await noReceiving().isChecked(), 'No-sending preset must preserve receiving intent');
  assert(await noSending().isChecked());
  assert.equal(await regular().isChecked(), false);
  assert(await reporting().isChecked());
  await save();
  await page.getByText(/Sending: prohibited\. Receiving: prohibited\. Regular reports: not expected/).waitFor();

  await page.getByRole('button', {name: 'Edit mail expectations', exact: true}).click();
  await noSending().uncheck();
  await noReceiving().uncheck();
  await regular().check();
  await save();
  const refresh = routes.getByRole('button', {name: 'Check Return-Path SPF', exact: true});
  await refresh.click();
  await route.getByText(/^Checked: \d/).waitFor({timeout: 150000});
  for (const width of [1366, 768, 390, 320]) {
    await page.setViewportSize({width, height: 1000});
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), `Return-Path and intent UI overflows at ${width}px`);
  }

  const viewer = await browser.newPage();
  await viewer.request.post(`${base}/demo/sign-in/viewer`);
  await viewer.goto(`${base}/domains/${domain}`);
  await viewer.getByText('Mail expectations', {exact: true}).waitFor();
  assert.equal(await viewer.getByRole('button', {name: 'Edit mail expectations', exact: true}).count(), 0);
  assert.equal(await viewer.getByRole('button', {name: 'Check Return-Path SPF', exact: true}).count(), 0);
  await viewer.getByText(`mailer.${domain} (custom subdomain observed)`, {exact: true}).waitFor();
  assert.deepEqual(errors, []);
  console.log('Return-Path browser checks passed: null-apex sending, receiver alignment evidence, live SPF, independent preset persistence, read-only permissions and responsive layouts.');
} finally {
  await browser.close();
}
