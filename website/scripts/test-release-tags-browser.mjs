import assert from 'node:assert/strict';
import {readdirSync, readFileSync} from 'node:fs';
import {chromium} from 'playwright';

const base = process.env.WEBSITE_TEST_URL ?? 'http://127.0.0.1:3127';
const labels = {minor: 'Minor', patch: 'Patch', security: 'Security', stability: 'Stability', 'new-features': 'New Features', fixes: 'Fixes'};
const counts = Object.fromEntries(Object.keys(labels).map(tag => [tag, 0]));
const releaseFiles = readdirSync('blog').filter(file => /-v\d/.test(file));
for (const file of releaseFiles) {
  const contents = readFileSync(`blog/${file}`, 'utf8');
  const tags = contents.match(/^tags: \[(.+)\]$/m)[1].split(',').map(tag => tag.trim());
  const [, , minor, patch] = contents.match(/^slug: v(\d+)-(\d+)-(\d+)$/m);
  assert.deepEqual(tags.filter(tag => ['major', 'minor', 'patch'].includes(tag)), [Number(patch) ? 'patch' : Number(minor) ? 'minor' : 'major']);
  for (const tag of tags) if (tag in counts) counts[tag]++;
}

const browser = await chromium.launch({channel: 'msedge', headless: true});
try {
  const page = await browser.newPage({viewport: {width: 1366, height: 900}});
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.goto(`${base}/releases-updates/`);
  const widget = page.getByRole('region', {name: 'Release tags'});
  await widget.waitFor();
  assert.equal(await widget.getByRole('link', {name: /^Major/}).count(), 0, 'Unused tags must not link to missing archive pages');
  const sidebar = page.getByRole('navigation', {name: 'Blog recent posts navigation'});
  assert(await sidebar.locator('a').first().evaluate((link, heading) =>
    Boolean(link.compareDocumentPosition(heading) & Node.DOCUMENT_POSITION_FOLLOWING),
  await widget.getByRole('heading', {name: 'Browse by tag'}).elementHandle()));

  for (const [tag, label] of Object.entries(labels)) {
    await widget.getByRole('link', {name: `${label} (${counts[tag]})`, exact: true}).click();
    await page.waitForURL(`**/releases-updates/tags/${tag}/`);
    await page.locator('main h1').waitFor();
    assert.match(await page.locator('main h1').innerText(), new RegExp(`^${counts[tag]} posts? tagged`));
    assert.equal(await widget.getByRole('link', {name: `${label} (${counts[tag]})`, exact: true}).getAttribute('aria-current'), 'page');
    const articles = page.locator('main article');
    assert(await articles.count() > 0);
    for (const article of await articles.all()) {
      assert(await article.locator(`a[href="/releases-updates/tags/${tag}/"]`).count() > 0);
    }
  }

  await widget.getByRole('link', {name: `Patch (${counts.patch})`, exact: true}).click();
  await page.waitForURL('**/releases-updates/tags/patch/');
  await page.locator('a.pagination-nav__link--next').click();
  await page.waitForURL('**/releases-updates/tags/patch/page/2/');
  assert.equal(await widget.getByRole('link', {name: `Patch (${counts.patch})`, exact: true}).getAttribute('aria-current'), 'page');
  assert.equal(await widget.locator('a[aria-current="page"]').count(), 1);
  await page.reload();
  await widget.waitFor();
  assert.equal(await widget.getByRole('link', {name: `Patch (${counts.patch})`, exact: true}).getAttribute('aria-current'), 'page');
  await widget.getByRole('link', {name: `Security (${counts.security})`, exact: true}).click();
  await page.waitForURL('**/releases-updates/tags/security/');
  assert.equal(await widget.getByRole('link', {name: `Patch (${counts.patch})`, exact: true}).getAttribute('aria-current'), null);
  assert.equal(await widget.getByRole('link', {name: `Security (${counts.security})`, exact: true}).getAttribute('aria-current'), 'page');

  await page.goto(`${base}/releases-updates/v0-14-1/`);
  await widget.waitFor();
  const archiveLink = widget.getByRole('link', {name: 'All Release Notes', exact: true});
  assert(await widget.getByRole('link', {name: 'All tags', exact: true}).evaluate((tagsLink, archive) =>
    Boolean(tagsLink.compareDocumentPosition(archive) & Node.DOCUMENT_POSITION_FOLLOWING),
  await archiveLink.elementHandle()));
  await archiveLink.click();
  await page.waitForURL('**/releases-updates/all-releases/');
  await page.getByRole('heading', {name: 'All Release Notes', exact: true}).waitFor();
  assert.equal(await page.locator('main a[href^="/releases-updates/v"]').count(), releaseFiles.length);
  for (const oldPath of ['/releases-updates/archive/', '/blog/archive/']) {
    await page.goto(`${base}${oldPath}`);
    await page.waitForURL('**/releases-updates/all-releases/');
    await page.getByRole('heading', {name: 'All Release Notes', exact: true}).waitFor();
  }
  await page.goto(`${base}/releases-updates/v0-14-1/`);
  await widget.waitFor();
  for (const theme of ['light', 'dark']) {
    await page.evaluate(theme => document.documentElement.setAttribute('data-theme', theme), theme);
    assert.notEqual(await widget.evaluate(element => getComputedStyle(element).borderTopColor), 'rgba(0, 0, 0, 0)');
    const tag = widget.getByRole('link', {name: `Security (${counts.security})`, exact: true});
    for (const state of ['hovered', 'selected']) {
      if (state === 'hovered') {
        await tag.hover();
      } else {
        await tag.click();
        await page.waitForURL('**/releases-updates/tags/security/');
        await page.mouse.move(1000, 0);
      }
      await tag.evaluate(element => Promise.all(element.getAnimations({subtree: true}).map(animation => animation.finished)));
      const ratios = await tag.evaluate(element => {
        const luminance = colour => {
          const channels = colour.match(/[\d.]+/g).slice(0, 3).map(Number).map(value => {
            const channel = value / 255;
            return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
          });
          return channels[0] * 0.2126 + channels[1] * 0.7152 + channels[2] * 0.0722;
        };
        const background = luminance(getComputedStyle(element).backgroundColor);
        return [element, element.querySelector('span')].map(text => {
          const foreground = luminance(getComputedStyle(text).color);
          return (Math.max(foreground, background) + 0.05) / (Math.min(foreground, background) + 0.05);
        });
      });
      assert(ratios.every(ratio => ratio >= 4.5), `${theme} ${state} tag label/count contrast must be at least 4.5:1; got ${ratios}`);
    }
    await page.goto(`${base}/releases-updates/v0-14-1/`);
    await widget.waitFor();
  }
  await page.setViewportSize({width: 390, height: 844});
  await page.getByRole('button', {name: 'Toggle navigation bar'}).click();
  await widget.waitFor({state: 'visible'});
  await widget.getByRole('link', {name: `Security (${counts.security})`, exact: true}).click();
  await page.waitForURL('**/releases-updates/tags/security/');
  await page.locator('main h1').waitFor();
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth));
  assert.deepEqual(errors, []);
  console.log('Release tag counts, filtering, pagination, archive links and redirects, sidebar placement, post pages, themes and mobile navigation passed.');
} finally {
  await browser.close();
}
