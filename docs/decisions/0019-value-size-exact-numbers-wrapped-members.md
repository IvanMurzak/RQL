# ADR-0019: A value has a size, shown numbers are the numbers, members can be wrapped

**Status:** accepted (2026-11-30, part of retiring ReflectorNet in the engine plugins). Spec §6, §10, §12, §13; all three runtimes,
except where the feature matrix says otherwise.

## Problems

* A result past `MaxFullResultBytes` fell back to three levels and 20 elements, which bound each list and not their product:
  Unity's `TouchSimulation.simulatedTouchscreen` was 199 KB of text. A cell with a long text had no bound at all: `maxOutputBytes`
  drops whole rows and always keeps the first.
* The agent text cut numbers to 15 digits without a sign of it: copied into a literal, `0.1234567890123456789` was another number.
* Adapters that guard members (Unity: getters that crash the process) had to replace them, which lost the member's validation and
  "read-only by decision", both internal, and could not be done to plain structs, whose virtual setters are refused.

## Decisions

1. **One value has at most `MaxValueBytes`, 32 768 bytes**: a presented item, a query's item, cell or scalar. About 8 000 tokens
   (dense JSON: up to 13 000), under the 25 000 tokens Claude Code takes of one tool
   result by default. Twice `MaxFullResultBytes`, so nothing ADR-0018 shows whole changes; half of `maxOutputBytes`, so a list still has 64 KB.
   Outputs of today stay: the largest result of the fixtures is 2.2 KB, of the recorded evaluation runs 0.8 KB, and 32 KB is
   15 times that. The host's setting; a request's `maxOutputBytes` replaces it, so whoever asks for more gets it.
2. **The room is shared, not used up**: the members of an object (the cells of a first row) are whole while small, and the large ones
   share the rest. Depth-first cutting would show the first member and hide the last. A list keeps its first elements, as `maxListItems`
   does; a text its beginning. Never shortened: `$ref`s, numbers and keys, whose parts are other values.
3. **Every place says what is missing** (`"…+N"`, `"…": "+N"`) and one warning names the places and how to read them (a path with
   `skip` / `first`, `substring`; for an object `ref()` gives back, with its reference). `truncated` stays what it was: rows and items.
   The same marker as of `maxListItems`: one thing to learn.
4. **Shortening is done on the encoded value**, so no getter runs twice and no sequence is read twice; what is written before that is
   bounded as it was (ADR-0016). The algorithm is the same in the three runtimes (the `fit-*` golden cases).
5. **Numbers show every digit they have** when 15 do not hold them. `0.1 + 0.2` shows `0.30000000000000004` again: it is that number, and
   a marker (`~0.3`) would be text no literal takes. Measured: +0.06 % text over the execution fixtures (8 of 1 626 values),
   +0.49 % over the adapter fixtures (10 of 578, vector math), 0 % for stored members of the sample world; averages and sums gain 2–11 characters.
   Everything with 15 digits or less is written as before. Text an adapter writes (`(1, 2, 3)`) stays §13's, rounded by the adapter.
6. **`MemberTable.Wrap`** replaces accessors and keeps the member: attributes, order, policy, "read-only by decision", `init`, JSON names and
   converter, constructor binding. It takes plain delegates, not decorators, because the own accessors are public and guards are on hot paths
   (C++ passes the own accessor instead: its adapters see a base pointer, the accessor needs the type's). Both validations run, the wrapper's
   first: a guard must answer before anything touches the object. A literal built by a constructor has no object to ask before, so a wrapped member's
   validation runs on the built one.

## Not done

* The text of diagnostics and cell-error notes is not part of a value's size.
* A wrapper does not change the member's type: a guard that reads as null is described by the member's own type.
* Looking up an absent key of a map with adapter-encoded keys still compares every key's text (ADR-0018).
