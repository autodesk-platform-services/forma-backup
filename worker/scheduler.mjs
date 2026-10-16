const DAY_MS = 24 * 60 * 60 * 1000;
const MINUTE_MS = 60 * 1000;
const formatters = new Map();
const occurrences = new Map();

/** Validate and normalize the public, local-time schedule representation. */
export function validateSchedule(input) {
  if (!input || typeof input !== 'object' || Array.isArray(input)) {
    throw new TypeError('A schedule object is required.');
  }
  if (input.cadence !== 'daily' && input.cadence !== 'weekly') {
    throw new RangeError('Schedule cadence must be daily or weekly.');
  }
  if (typeof input.time !== 'string' || !/^([01]\d|2[0-3]):[0-5]\d$/.test(input.time)) {
    throw new RangeError('Schedule time must use HH:mm in the 24-hour clock.');
  }
  if (typeof input.timeZone !== 'string' || !input.timeZone.trim() || /^[+-]/.test(input.timeZone.trim())) {
    throw new RangeError('Schedule timeZone must be an IANA time zone.');
  }
  let timeZone;
  try {
    timeZone = new Intl.DateTimeFormat('en', { timeZone: input.timeZone.trim() }).resolvedOptions().timeZone;
  } catch {
    throw new RangeError('Schedule timeZone must be an IANA time zone.');
  }
  const schedule = { cadence: input.cadence, time: input.time, timeZone };
  if (input.cadence === 'weekly') {
    if (!Number.isInteger(input.weekday) || input.weekday < 0 || input.weekday > 6) {
      throw new RangeError('Weekly schedules require weekday from 0 (Sunday) to 6 (Saturday).');
    }
    schedule.weekday = input.weekday;
  }
  return schedule;
}

/**
 * Return the most recent due local occurrence, with at most 24 hours of catch-up.
 * Persist its key when enqueueing: repeated polls and repeated DST hours share it.
 * scheduledAt is an ISO UTC string; the key uses the intended local date and time.
 */
export function dueOccurrence(input, { now = new Date(), lastOccurrence = null, createdAt } = {}) {
  const schedule = validateSchedule(input);
  const nowMs = instant(now, 'now');
  const createdMs = createdAt == null ? -Infinity : instant(createdAt, 'createdAt');
  const today = localParts(nowMs, schedule.timeZone);
  const dates = [today, previousDate(today)];
  const candidates = [];

  for (const date of dates) {
    if (schedule.cadence === 'weekly' && new Date(dateStamp(date)).getUTCDay() !== schedule.weekday) continue;
    const scheduledMs = occurrenceAt(schedule, date);
    if (scheduledMs == null || scheduledMs > nowMs || scheduledMs < nowMs - DAY_MS || scheduledMs < createdMs) continue;
    const key = `${schedule.cadence}:${schedule.timeZone}:${dateKey(date)}:${schedule.time}`;
    candidates.push({ key, scheduledMs });
  }

  candidates.sort((a, b) => b.scheduledMs - a.scheduledMs);
  const latest = candidates[0];
  // Never fall back to an older occurrence after the newest one was enqueued.
  if (!latest || latest.key === lastOccurrence) return null;
  return { key: latest.key, scheduledAt: new Date(latest.scheduledMs).toISOString() };
}

function instant(value, name) {
  const ms = value instanceof Date ? value.getTime() : new Date(value).getTime();
  if (!Number.isFinite(ms)) throw new RangeError(`${name} must be a valid date.`);
  return ms;
}

function formatter(timeZone) {
  if (!formatters.has(timeZone)) {
    formatters.set(timeZone, new Intl.DateTimeFormat('en-CA-u-ca-gregory-nu-latn', {
      timeZone, year: 'numeric', month: '2-digit', day: '2-digit',
      hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
    }));
  }
  return formatters.get(timeZone);
}

function localParts(ms, timeZone) {
  const values = {};
  for (const part of formatter(timeZone).formatToParts(new Date(ms))) {
    if (part.type !== 'literal') values[part.type] = Number(part.value);
  }
  return values;
}

function dateStamp({ year, month, day }) {
  return Date.UTC(year, month - 1, day);
}

function dateKey({ year, month, day }) {
  return `${String(year).padStart(4, '0')}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`;
}

function previousDate(date) {
  const previous = new Date(dateStamp(date) - DAY_MS);
  return { year: previous.getUTCFullYear(), month: previous.getUTCMonth() + 1, day: previous.getUTCDate() };
}

function occurrenceAt(schedule, date) {
  const cacheKey = `${schedule.timeZone}:${dateKey(date)}:${schedule.time}`;
  if (occurrences.has(cacheKey)) return occurrences.get(cacheKey);
  const [hour, minute] = schedule.time.split(':').map(Number);
  const targetMinute = hour * 60 + minute;
  const midnight = dateStamp(date);
  const target = midnight + targetMinute * MINUTE_MS;

  // Sample both sides of the date to obtain the offsets around any transition.
  const offsets = new Set();
  for (let delta = -48; delta <= 48; delta += 6) {
    const sample = target + delta * 60 * MINUTE_MS;
    const parts = localParts(sample, schedule.timeZone);
    offsets.add(dateStamp(parts) + (parts.hour * 60 + parts.minute) * MINUTE_MS - sample);
  }

  let result = null;
  // A skipped spring-forward time advances to the first existing local minute
  // on that same date. A repeated fall-back minute chooses its first instant.
  for (let localMinute = targetMinute; localMinute < 24 * 60; localMinute += 1) {
    const matches = [];
    for (const offset of offsets) {
      const candidate = midnight + localMinute * MINUTE_MS - offset;
      const parts = localParts(candidate, schedule.timeZone);
      if (parts.year === date.year && parts.month === date.month && parts.day === date.day
        && parts.hour * 60 + parts.minute === localMinute) {
        matches.push(candidate);
      }
    }
    if (matches.length) {
      result = Math.min(...matches);
      break;
    }
  }
  if (occurrences.size >= 2048) occurrences.delete(occurrences.keys().next().value);
  occurrences.set(cacheKey, result);
  return result;
}
