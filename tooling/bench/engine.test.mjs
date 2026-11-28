import assert from 'node:assert/strict';
import test from 'node:test';
import { summarize } from './engine.mjs';

const config = { minimumTokenSavingsRate: 0.3 };
const result = {
  armA: { tokensApprox: 1000, hit: false, recall: 0.5 },
  armARanked: { tokensApprox: 800, pointerTokensApprox: 20, hit: true, recall: 1 },
  armB: { tokensApprox: 10, elapsedMs: 5, hit: true, recall: 1 },
};

test('applies the savings threshold to ranked grep pointers', () => {
  assert.equal(summarize([result], config).decision.verdict, 'PASS');
  const expensive = { ...result, armB: { ...result.armB, tokensApprox: 19 } };
  assert.equal(summarize([expensive], config).decision.verdict, 'STOP_AND_REPORT');
});

test('rejects worse recall even when full task hit counts are equal', () => {
  const partial = { ...result, armARanked: { ...result.armARanked, hit: false, recall: 0.75 } };
  const missed = { ...partial, armB: { ...partial.armB, hit: false, recall: 0.5 } };
  assert.equal(summarize([result, missed], config).decision.verdict, 'STOP_AND_REPORT');
});
