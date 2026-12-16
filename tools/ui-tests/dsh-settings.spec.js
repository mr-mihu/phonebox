// Settings › AI agents › DeepSeek Harness: its own setting card (like Hermes), holding the sessions and approval
// switches, plus the one-click install/remove of the DSH phone-bridge bundle into a chosen DSH profile.
const { test, expect } = require('@playwright/test');

async function openDsh(page) {
  await page.goto('/settings/#s/ai/deepseek-harness');
  await expect(page.locator('#general .card[data-slug="deepseek-harness"]')).toBeVisible();
  await expect(page.locator('#dshPluginTarget option')).toHaveCount(2);
}

test('DeepSeek Harness has its own AI agents setting with the plugin install button and its switches', async ({ page }) => {
  await openDsh(page);
  const indexRow = page.locator('#nav .idx-group[data-area="ai"] a[data-slug="deepseek-harness"]');
  await expect(indexRow).toBeVisible();
  await expect(indexRow).toHaveText(/DeepSeek Harness/);

  const card = page.locator('#general .card[data-slug="deepseek-harness"]');
  await expect(card.locator('#dshPluginBtn')).toBeVisible();
  await expect(card.locator('#dshPluginBtn')).toHaveText('Install plugin');
  await expect(card.locator('#dshPluginTarget option')).toHaveText(['desktop', 'web']);
  await expect(card.locator('#dshPluginState')).toHaveText('Not installed in this profile');
  for (const bind of ['dsh.phoneApprovals', 'dsh.onlyWhenAway', 'dsh.timeoutSec', 'dsh.sessions', 'dsh.shareSessionTitles', 'dsh.shareConversation', 'dsh.home'])
    await expect(card.locator(`[data-bind="${bind}"]`)).toHaveCount(1);

  // The DSH settings are no longer mixed into the AI coding agent approval prompt card.
  const approvals = page.locator('#general .card', { has: page.locator('h3', { hasText: 'AI coding agent permission prompts' }) });
  await expect(approvals.locator('[data-bind^="dsh."]')).toHaveCount(0);
  await expect(approvals.locator('h3')).not.toContainText('DeepSeek Harness');
});

test('the settings card installs and removes the plugin in the selected profile only', async ({ page }) => {
  await openDsh(page);
  const card = page.locator('#general .card[data-slug="deepseek-harness"]');

  await card.locator('#dshPluginTarget').selectOption('web');
  await expect(card.locator('#dshPluginState')).toHaveText('Not installed in this profile');
  await card.locator('#dshPluginBtn').click();
  await expect(card.locator('#dshPluginState')).toHaveText('Installed in this profile');
  await expect(card.locator('#dshPluginBtn')).toHaveText('Remove plugin');

  // The desktop profile was not touched.
  await card.locator('#dshPluginTarget').selectOption('desktop');
  await expect(card.locator('#dshPluginState')).toHaveText('Not installed in this profile');
  await expect(card.locator('#dshPluginBtn')).toHaveText('Install plugin');
  await card.locator('#dshPluginTarget').selectOption('web');
  await expect(card.locator('#dshPluginState')).toHaveText('Installed in this profile');

  await card.locator('#dshPluginBtn').click();
  await expect(card.locator('#dshPluginState')).toHaveText('Not installed in this profile');
  await expect(card.locator('#dshPluginBtn')).toHaveText('Install plugin');
});

test('the card follows the interface language, showing the Chinese strings in Chinese', async ({ page }) => {
  await openDsh(page);
  await page.evaluate(async () => {
    const r = await fetch('/api/settings');
    const cfg = await r.json();
    cfg.display = { ...(cfg.display || {}), language: 'zh' };
    await fetch('/api/settings', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(cfg) });
  });
  await page.reload();
  await expect(page.locator('#general .card[data-slug="deepseek-harness"]')).toBeVisible();
  const card = page.locator('#general .card[data-slug="deepseek-harness"]');
  await expect(card.locator('#dshPluginState')).toHaveText('未安装在此配置中');
  await expect(card.locator('#dshPluginBtn')).toHaveText('安装插件');
});
