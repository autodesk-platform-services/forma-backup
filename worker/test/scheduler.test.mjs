import test from 'node:test';
import assert from 'node:assert/strict';
import { validateSchedule, dueOccurrence } from '../scheduler.mjs';

const daily = { cadence: 'daily', time: '09:30', timeZone: 'America/New_York' };

test('normalizes schedules and strips irrelevant properties', () => {
  assert.deepEqual(validateSchedule({ ...daily, timeZone: '  America/New_York  ', weekday: 4, token: 'unused' }), daily);
  assert.deepEqual(validateSchedule({ cadence: 'weekly', time: '00:00', timeZone: 'UTC', weekday: 0 }), {
    cadence: 'weekly', time: '00:00', timeZone: 'UTC', weekday: 0,
  });
});

test('rejects invalid schedules', () => {
  for (const input of [null, [], {}, { ...daily, cadence: 'monthly' }, { ...daily, time: '9:30' },
    { ...daily, time: '24:00' }, { ...daily, time: '10:60' }, { ...daily, timeZone: 'Not/A_Zone' },
    { ...daily, timeZone: '+02:00' }, { ...daily, timeZone: '' },
    { ...daily, cadence: 'weekly' }, { ...daily, cadence: 'weekly', weekday: 7 },
    { ...daily, cadence: 'weekly', weekday: 1.5 }]) {
    assert.throws(() => validateSchedule(input));
  }
});

test('daily schedule uses its time zone and becomes due at the minute boundary', () => {
  assert.equal(dueOccurrence(daily, { now: '2026-10-16T13:29:59Z', createdAt: '2026-10-16T00:00:00Z' }), null);
  const due = dueOccurrence(daily, { now: '2026-10-16T13:30:00Z', createdAt: '2026-10-16T00:00:00Z' });
  assert.equal(due.scheduledAt, '2026-10-16T13:30:00.000Z');
  assert.equal(due.key, 'daily:America/New_York:2026-10-16:09:30');
});

test('returns only the most recent occurrence and suppresses duplicate polls', () => {
  const now = '2026-10-16T13:30:00Z';
  const due = dueOccurrence(daily, { now });
  assert.equal(dueOccurrence(daily, { now, lastOccurrence: due.key }), null);
  // Both today and yesterday are in the inclusive 24-hour window here.
  assert.equal(dueOccurrence(daily, { now, lastOccurrence: due.key }), null);
});

test('catches up the previous local date without scheduling before job creation', () => {
  const due = dueOccurrence(daily, { now: '2026-10-17T12:00:00Z' });
  assert.equal(due.scheduledAt, '2026-10-16T13:30:00.000Z');
  assert.equal(dueOccurrence(daily, { now: '2026-10-17T12:00:00Z', createdAt: '2026-10-16T13:30:00.001Z' }), null);
  assert.equal(dueOccurrence(daily, { now: '2026-10-17T12:00:00Z', createdAt: '2026-10-18T00:00:00Z' }), null);
});

test('weekly schedules run on the configured local weekday with bounded catch-up', () => {
  const weekly = { ...daily, cadence: 'weekly', weekday: 5 };
  assert.equal(dueOccurrence(weekly, { now: '2026-10-15T14:00:00Z' }), null);
  assert.equal(dueOccurrence(weekly, { now: '2026-10-16T13:29:59Z' }), null);
  assert.equal(dueOccurrence(weekly, { now: '2026-10-16T13:30:00Z' }).scheduledAt, '2026-10-16T13:30:00.000Z');
  assert.equal(dueOccurrence(weekly, { now: '2026-10-17T13:30:00Z' }).scheduledAt, '2026-10-16T13:30:00.000Z');
  assert.equal(dueOccurrence(weekly, { now: '2026-10-17T13:30:00.001Z' }), null);
  assert.equal(dueOccurrence(weekly, { now: '2026-10-19T00:00:00Z' }), null);
});

test('spring DST skipped time runs at the first existing local minute', () => {
  const spring = { ...daily, time: '02:30' };
  const createdAt = '2026-03-08T00:00:00Z';
  assert.equal(dueOccurrence(spring, { now: '2026-03-08T06:59:59Z', createdAt }), null);
  const due = dueOccurrence(spring, { now: '2026-03-08T07:00:00Z', createdAt });
  assert.equal(due.scheduledAt, '2026-03-08T07:00:00.000Z');
  assert.equal(due.key, 'daily:America/New_York:2026-03-08:02:30');
  assert.equal(dueOccurrence(spring, { now: '2026-03-08T07:30:00Z', lastOccurrence: due.key, createdAt }), null);
});

test('fall DST repeated hour has one occurrence at the first instant', () => {
  const fall = { ...daily, time: '01:30' };
  const due = dueOccurrence(fall, { now: '2026-11-01T05:30:00Z' });
  assert.equal(due.scheduledAt, '2026-11-01T05:30:00.000Z');
  assert.equal(dueOccurrence(fall, { now: '2026-11-01T06:15:00Z' }).key, due.key);
  assert.equal(dueOccurrence(fall, { now: '2026-11-01T06:30:00Z', lastOccurrence: due.key }), null);
});

test('spring transition also supports a 30-minute gap', () => {
  const schedule = { cadence: 'daily', time: '02:15', timeZone: 'Australia/Lord_Howe' };
  const due = dueOccurrence(schedule, { now: '2026-10-03T15:30:00Z' });
  assert.equal(due.scheduledAt, '2026-10-03T15:30:00.000Z');
  assert.match(due.key, /2026-10-04:02:15$/);
});

test('weekly DST occurrences use the local weekday and same transition policy', () => {
  const schedule = { cadence: 'weekly', time: '02:30', timeZone: 'America/New_York', weekday: 0 };
  assert.equal(dueOccurrence(schedule, { now: '2026-03-08T07:00:00Z' }).scheduledAt, '2026-03-08T07:00:00.000Z');
});

test('catch-up excludes yesterday when fall DST makes it more than 24 hours old', () => {
  const schedule = { cadence: 'daily', time: '03:00', timeZone: 'America/New_York' };
  assert.equal(dueOccurrence(schedule, { now: '2026-11-01T07:30:00Z' }), null);
});

test('local date boundaries work for non-hour offsets and the year boundary', () => {
  const schedule = { cadence: 'daily', time: '00:15', timeZone: 'Asia/Kathmandu' };
  const due = dueOccurrence(schedule, { now: '2026-12-31T18:30:00Z' });
  assert.equal(due.scheduledAt, '2026-12-31T18:30:00.000Z');
  assert.match(due.key, /2027-01-01:00:15$/);
});

test('invalid polling dates are rejected', () => {
  assert.throws(() => dueOccurrence(daily, { now: 'not-a-date' }), /now must be a valid date/);
  assert.throws(() => dueOccurrence(daily, { createdAt: new Date(NaN) }), /createdAt must be a valid date/);
});
