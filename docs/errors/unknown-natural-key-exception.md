# UnknownNaturalKeyException

`Fisher.Exceptions.UnknownNaturalKeyException` in the `Fisher` package.

**Fisher 2.0 no longer throws this exception.** The type is kept so that code catching it still compiles, but such a
`catch` never runs.

Fisher 1.x threw it when a natural key resolved to no live stream. Since Fisher 2.0, as in Marten 10 and Polecat 6:

- a fetch for writing by a key that names no live stream starts a new stream at version 0;
- `FetchLatest` by such a key returns null.

## What to do

Remove the `catch`. Check for a new stream, or a null from `FetchLatest`, instead.

## Related

- [A key no stream has yet](/events/natural-keys#unknown-key)

<AiSkillCallout covers="Fisher.Exceptions.UnknownNaturalKeyException" />
