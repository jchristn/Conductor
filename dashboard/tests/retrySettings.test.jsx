import { it, expect } from 'vitest';
import { createDefaultRetry, normalizeRetry, retryToPayload, parseRetryStatusCodes } from '../src/views/VirtualModelRunners';

it('defaults retries to enabled with server-matching values', () => {
  expect(retryToPayload(createDefaultRetry())).toEqual({
    Enabled: true, MaxAttempts: 2, RetryOnConnectionFailure: true, RetryOnTimeout: false, RetryOnStatusCodes: [429, 500, 502, 503, 504]
  });
});

it('round-trips server settings through the form', () => {
  const form = normalizeRetry({ Enabled: false, MaxAttempts: 4, RetryOnConnectionFailure: false, RetryOnTimeout: true, RetryOnStatusCodes: [429, 503] });
  expect(form.StatusCodesText).toBe('429, 503');
  expect(retryToPayload(form)).toEqual({
    Enabled: false, MaxAttempts: 4, RetryOnConnectionFailure: false, RetryOnTimeout: true, RetryOnStatusCodes: [429, 503]
  });
});

it('treats a missing Retry object as the server defaults', () => {
  expect(normalizeRetry(undefined)).toEqual(createDefaultRetry());
  expect(retryToPayload(undefined)).toEqual(retryToPayload(createDefaultRetry()));
});

it('keeps an explicitly empty status code list empty', () => {
  expect(normalizeRetry({ RetryOnStatusCodes: [] }).StatusCodesText).toBe('');
  expect(retryToPayload({ Enabled: true, MaxAttempts: 2, StatusCodesText: '' }).RetryOnStatusCodes).toEqual([]);
});

it('parses status codes, dropping blanks, non-numbers, and duplicates', () => {
  expect(parseRetryStatusCodes(' 429, ,abc,500,429,503 ')).toEqual([429, 500, 503]);
});

it('clamps max attempts to 1 through 10 and falls back to 2 when blank', () => {
  expect(retryToPayload({ MaxAttempts: '0', StatusCodesText: '' }).MaxAttempts).toBe(1);
  expect(retryToPayload({ MaxAttempts: '25', StatusCodesText: '' }).MaxAttempts).toBe(10);
  expect(retryToPayload({ MaxAttempts: '', StatusCodesText: '' }).MaxAttempts).toBe(2);
});
