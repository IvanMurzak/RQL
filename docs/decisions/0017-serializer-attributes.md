# ADR-0017: Serializer attributes mean what their author said

**Status:** accepted (2026-11-30, part of retiring ReflectorNet in the engine plugins, where RQL becomes the only value layer for
tool arguments and results). Implemented in the spec (§4.1, §6, §8, §13 "Serializer attributes") and .NET; the comparison of
dates with text in TypeScript too.

## Problem

A type with `[JsonConverter]` was built and shown member by member: a `Money` its author reads from `"5 USD"` took
`{Amount: 5}`, skipping the converter's checks, and showed its internals. `[JsonIgnore]` members were shown and could be set.
`JsonElement`, `StringBuilder` and `Memory<T>` were shown without their content. `where D == "2020-01-02"` was unknown.

## Decisions

1. **In RQL, not in the tool binding.** Values occur inside lists, maps, members, constructor arguments and query cells, which
   only RQL walks. System.Text.Json is a dependency already. On by default, one switch (`RqlEngine.SerializerAttributes`).
2. **The converter is the last adapter**, one direction at a time: an adapter that defers leaves the value to it. Never member by
   member: an error is better than a value the author's code did not see.
3. **It always runs inside the serializer.** Null handling, factories, derived attributes, "read too much" and options behave as
   the author tested them, and no generic helper per type is needed (IL2CPP, NativeAOT). The converter is given to a property of a holder
   type through the serializer's contract model: the options it gets do not have it (one added to the options would recurse without end),
   and it wins over the converters of the options. System.Text.Json prefers those to a type's own; ReflectorNet's options have one for
   every enum, which would have replaced every author's.
4. **Reading follows System.Text.Json's non-inheritance, writing does not.** A `Circle` argument is not read by `Shape`'s converter. A `Circle` result is written
   by it, since RQL encodes runtime values, for which the declared type (which System.Text.Json uses) is not known in lists, cells and adapters.
5. **Whole values against paths.** Attributes describe JSON, so they rule literals, arguments and values shown in full. A path names a member
   of a live object: hiding a game's field from `rql-mutate` because its save file skips it would take away what RQL is for.
   So `set` of an ignored member by path is allowed, and a member's own converter is not used by paths in either direction.
   (Amended by ADR-0021: a path's `set` gives the converter what the member's type refuses.)
6. **Overloads never run converters while checking**, and take one only when nothing else fits, dates and constructors included (ADR-0018):
   no call changes its meaning, except that a type with a converter is no longer built member by member.
7. **Enums keep their names.** `[JsonConverter(typeof(JsonStringEnumConverter))]` is common; `"Plain.Slow"`, `"slow"` and host aliases must go on working.
   The converter is asked first because its numbers may mean other entries.
8. `[NonSerialized]` hides a field (Unity's rule for its objects, and ReflectorNet's). `[IgnoreDataMember]` is treated as
   `[JsonIgnore]` though System.Text.Json ignores it: the author said the member is no data, and it stays reachable by path.
9. `[JsonInclude]` opens non-public setters to literals only. Non-public members stay out: RQL shows nothing its host did not make public.
10. Newtonsoft's converters are not run (no dependency, another token model); the host logs once per type what to do.
11. **Dates compare by value with text**, as enums do: a text that stands for no value is not equal, so `!=` keeps the item.
    Text that is no date is incomparable for `<`.

12. **A value becomes JSON as it is shown, or not at all.** A live struct or object is refused where JSON is wanted: the serializer would
    take its members by its own rules (a `[RqlIgnore]` member, fields left out, a whole object graph).

## Not done

* A presented value's declared type (`[JsonPolymorphic]` discriminators in results).
* `where Price == "5 USD"` for a converter's class or struct: unknown, as for any struct against a literal.
* `starts-with` on dates.
* Fractions of more than 28 digits in literals nested in other values (§12, ADR-0018); `RqlEngine.TryConvertValue` keeps those of a whole JSON value.
* `Memory<T>` under NativeAOT: an error that says so (its members are found by reflection).
