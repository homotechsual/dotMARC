import assert from 'node:assert/strict';
import {chromium} from 'playwright';

const base = process.env.INVENTORY_TEST_URL ?? 'http://127.0.0.1:5187';
const browser = await chromium.launch({channel: 'msedge', headless: true});
const errors = [];
try {
  const page = await browser.newPage({viewport: {width: 1366, height: 1000}});
  page.on('pageerror', error => errors.push(error.message));
  await page.request.post(`${base}/demo/sign-in/admin`);
  const open = async domain => {
    await page.goto(`${base}/domains/${domain}`);
    const edit = page.getByRole('button', {name: 'Edit MX', exact: true});
    await edit.waitFor();
    await page.waitForFunction(() => window.Blazor !== undefined);
    await edit.click();
    await page.getByRole('dialog').getByText(`Edit MX for ${domain}`, {exact: true}).waitFor();
  };
  await open('shop.aurora-retail.example');
  const dialog = page.getByRole('dialog');
  const review = dialog.getByRole('button', {name: 'Review changes', exact: true});
  assert(await review.isDisabled(), 'Empty server must not be pushable');
  await dialog.getByLabel('Mail server', {exact: true}).fill('192.0.2.1');
  assert(await review.isDisabled(), 'IP address is not an MX exchange hostname');
  await dialog.getByLabel('Mail server', {exact: true}).fill('mail.example');
  await review.waitFor({state: 'visible'});
  await page.waitForFunction(() => ![...document.querySelectorAll('.mud-dialog button')].find(button => button.textContent.includes('Review changes')).disabled);
  await dialog.getByRole('button', {name: 'Add mail server', exact: true}).click();
  await dialog.getByLabel('Mail server', {exact: true}).nth(1).fill('backup.example');
  await dialog.getByLabel('Priority', {exact: true}).nth(1).fill('20');
  await dialog.getByText('shop.aurora-retail.example MX 20 backup.example.', {exact: true}).waitFor();
  for (const width of [1366, 768, 390, 320]) {
    await page.setViewportSize({width, height: 1000});
    assert(await dialog.evaluate(node => node.scrollWidth <= node.clientWidth + 1), `MX builder overflows at ${width}px`);
  }
  await dialog.getByRole('button', {name: 'This domain receives no mail', exact: true}).click();
  await dialog.getByText('shop.aurora-retail.example MX 0 .', {exact: true}).waitFor();
  assert(await review.isDisabled(), 'Null MX requires explicit acknowledgement');
  await dialog.getByRole('checkbox', {name: 'I understand this domain will not receive email', exact: true}).check();
  await review.click();
  await dialog.getByText('Review DNS changes', {exact: true}).waitFor();
  assert((await dialog.innerText()).includes('0 .'));
  const popupOpened = page.waitForEvent('popup');
  await dialog.getByRole('button', {name: 'Continue', exact: true}).click();
  const popup = await popupOpened;
  await popup.waitForEvent('close');
  await page.getByText('DNS record pushed. It can take a few minutes to propagate.', {exact: true}).waitFor();

  await page.getByRole('button', {name: 'Edit MX', exact: true}).click();
  await dialog.getByText('These are the current MX records; there is nothing to push.', {exact: true}).waitFor();
  assert.equal(await dialog.getByLabel('Mail server', {exact: true}).inputValue(), '.');
  assert(await review.isDisabled(), 'Unchanged set must not be pushable');
  await dialog.getByRole('button', {name: 'Cancel', exact: true}).click();

  await open('brightline-legal.example');
  await dialog.getByRole('button', {name: 'This domain receives no mail', exact: true}).click();
  await dialog.getByText(/No DNS push option is configured/).waitFor();
  assert(await dialog.getByRole('button', {name: 'Copy records', exact: true}).isEnabled());
  assert(await review.isDisabled(), 'Manual-only provider must not be pushable');
  await dialog.getByRole('button', {name: 'Cancel', exact: true}).click();

  const viewer = await browser.newPage();
  await viewer.request.post(`${base}/demo/sign-in/viewer`);
  await viewer.goto(`${base}/domains/shop.aurora-retail.example`);
  await viewer.getByText('Mail routing and authentication', {exact: true}).waitFor();
  assert.equal(await viewer.getByRole('button', {name: 'Edit MX', exact: true}).count(), 0);
  assert.deepEqual(errors, []);
  console.log('MX editor checks passed: validation, multi-server preview, null-MX acknowledgement, reviewed demo push, unchanged records, manual-only mode, permissions and responsive layouts.');
} finally {
  await browser.close();
}
