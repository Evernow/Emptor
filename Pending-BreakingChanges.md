# Pending breaking changes

Changes that would alter how an existing call or feature behaves for current
callers. They are **not** made now: existing behaviour stays as it is until the
next planned breaking release, when every change listed here takes effect
together.

**Next breaking release: 9.0**

When that release ships, move its entries to a "Done in 9.0" section (or remove
them) and name the next planned breaking release here.

## Planned for 9.0

### PlanTrip and EstimateTrip: `refresh` on every poll never leaves `pending`

- **Now:** a caller that sends `"refresh": true` again on every poll of
  `Emptor.PlanTrip` (or `Emptor.EstimateTrip`) gets `{"state":"pending"}`
  forever. Each call drops the cached listings and starts a new Universalis
  fetch, so the answer is never ready. Callers have to send `refresh` only on
  their first call.
- **Change:** a refresh refetches only listings at least 30 seconds old, the
  same rule `Emptor.GetCheapestPerWorld` already uses (`ListingService.Get`
  with `refreshOlderThan`). Polling with the same request then gets one
  refetch, then the answer.
- **Why it's breaking:** a caller that sends `refresh` again within 30 seconds
  expecting a brand-new fetch would get the cached answer instead.
- **Noted:** 2026-12-12.
