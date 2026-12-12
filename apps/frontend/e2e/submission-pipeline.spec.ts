import { test, expect } from '@playwright/test'

test('student submission completes through sandbox and LLM feedback', async ({ page }) => {
  test.setTimeout(120_000)

  await page.goto('/')

  await page.getByRole('button', { name: 'Register' }).click()
  await page.getByLabel('Username').fill(`pipeline-${Date.now()}`)
  await page.getByLabel('Password').fill('Pipeline-test-123!')
  await page.getByRole('button', { name: 'Create student account' }).click()

  await expect(page.getByText('01. Hello, kursus (L1)').last()).toBeVisible()
  await page.getByRole('combobox', { name: 'Feedback model' }).press('Enter')
  await page.getByRole('option', { name: 'Local LLM' }).click()

  const editor = page.locator('.monaco-editor').first()
  await expect(editor).toBeVisible()
  await editor.locator('.view-lines').getByText('return 0;').click()
  await page.keyboard.press('Home')
  await page.keyboard.insertText('printf("Hello, kursus! C programming.\\n");\n    ')

  const acceptedResponse = page.waitForResponse(
    (response) =>
      response.url().includes('/api/submissions/') &&
      response.request().method() === 'POST' &&
      response.status() === 202,
  )
  await page.getByRole('button', { name: 'Submit' }).click()
  const accepted = await acceptedResponse
  const { submissionId } = await accepted.json()

  const completedResponse = await page.waitForResponse(
    async (response) => {
      if (
        !response.url().endsWith(`/api/submissions/${submissionId}`) ||
        response.request().method() !== 'GET' ||
        response.status() !== 200
      ) {
        return false
      }

      const submission = await response.json()
      return submission.status === 'COMPLETED'
    },
    { timeout: 110_000 },
  )
  const submission = await completedResponse.json()

  expect(submission.sandboxOutput.compilation.success).toBe(true)
  expect(submission.sandboxOutput.testResults).toHaveLength(1)
  expect(submission.sandboxOutput.testResults[0].passed).toBe(true)
  expect(submission.taskSolved).toBe(true)
  expect(submission.llmFeedback).toContain('Mock LLM feedback')
  await expect(page.getByText('Mock LLM feedback', { exact: false })).toBeVisible()
})
