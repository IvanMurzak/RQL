# ADR-0021: What a result shows can be given back

**Status:** accepted (2026-11-30, part of retiring ReflectorNet in the engine plugins; found by Unity's matrix of 136 types × 41 shapes). Spec §4.1,
§4.5, §6, §7, §11, §13; .NET, and TypeScript and C++ where they have a counterpart (feature matrix). Continues ADR-0018.

## Problems

* Text inside a shown value had no quotes unless it held a separator: `{a:01234567-89ab-…}` failed as "invalid number '89a'", `red-1` was a
  subtraction, `Level/Player` a division, `True` a bool. An argument that failed as an expression was then taken as plain text: a whole
  `{InstanceID:…, Path:…}` became a *path*.
* `GameObject#12(Name)`, `{$ref: …}` and a stale reference were refused, or taken as a name by an adapter that takes any text.
* A value in an abstract, interface or `object` place did not say its type; an engine object in a value did not say its reference; a delegate
  showed its target.

## Decisions

1. **Quotes follow the reader, not a list of characters.** A text is bare exactly when the value parser reads that word as that text. One function
   asks the lexer, so they cannot drift apart. Texts that read as numbers keep their quotes (`"NaN"`), which costs nothing new.
   Measured: 6 of 521 rendered results of the fixtures and the sample world differ (3 of them in size
   tests), +28 characters of 117 537 (+0.02 %); Unity's goldens: 4 texts in the editor, 9 in a player, +2 characters each; Godot's: 86 texts of 12 485 lines. 
   Text on its own stays bare: a scalar, a cell or an item has nothing around it, and hosts pass it as it is.
2. **Markers stay bare** (`…`, `…+3`), because then they are refused. Quoted they would be taken as a text. A text shortened in a value is
   `"its beginning"…+12`, for the same reason.
3. **The reader learns the reference as it is shown**, rather than results being longer by `ref("…")` everywhere: `#` and `@` had no meaning in values.
   Only in values: queries keep `ref("…")`. Names that would end early are written as strings; references the reader does not read as their literal (`ref("…")` would leave out what is behind a space or parenthesis of a stale id).
4. **A reference is decided before adapters read text**, since an adapter of a reference type takes any text. The id is never cut: `Door (1)` that is gone is not
   `Door`. Refused when it must be one (it has the
   name in parentheses, or its type is one the host's objects have); `Enemy#2`, where nothing is called `Enemy`, is still a name.
5. **`{$ref, …}` is the object, and its other keys must be true.** Ignoring them would lose an edit (`{$ref: "Item#7", Price: 9}`) without a word; building a
   new object would lose the identity. So what results show beside the `$ref` is accepted, compared whole and to every digit, and anything else refused. A `name` alone is ignored, as in the text.
6. **`$type` where the place does not say the type**, also for a subclass in a place of its base class: given back without it, it would be the base class.
   The runtime's own types are left out, which also keeps literals for `object` from building them (no deserialization gadgets of the base library; types of other
   libraries in the process can be named, as they always could for interfaces; the host's literal policy and excluded types apply).
7. **Full names for `object`**, looked up in what is loaded (a name never loads an assembly). Of copies of one type (a plugin loaded again) the last, and none of a
   context that can be unloaded where there is another; a type that its name would not find shows none. A short name would need an index of every loaded type. Types without a namespace, as most of a game's, are short anyway.
8. **An object of the host's in a value is its reference.** Its members made values of a whole scene that could not be given back. On its own it
   shows both, since that is what the tool was asked for; inside another host object too (what they always showed, plus the `$ref`).
9. **A delegate is what it calls**, without the target: through it everything the owner holds is reachable.
10. **`set` asks the member's type first, then its converter**: queries and receipts show the type's form, and what `set` took keeps its meaning. The
    converter gets what was refused, such as the `5` a result shows of a `TimeSpan` in seconds. Literals keep to the converter alone (ADR-0017).

## What is shown and not taken (all refused with a reason)

* What ADR-0018 lists, except that texts of the agent text have their quotes now, and: a text that is exactly a marker; a delegate; a `$ref` with members that changed since; values of types that are not
  public or of the runtime's libraries in an abstract or `object` place; anonymous types; a member that only reads (Unity's `RectInt.xMax`).
* A list on its own is shown one element per line (with a count), each of which is taken; the lines together are not one value.
* The members beside a `$ref` where they were shortened (`scene:…`): the `$ref` alone, or with the name, is always taken.

## What is taken as something else

* A map with one key `$ref` whose text is a reference (or that and `name`), where any value is taken, is shown as that object and is it. Other such maps in
  `object` places are the object, too; where a map is declared they stay maps.

## Not done

* TypeScript and C++ have no values outside of queries, no agent text, no results and no `$type` or `$ref` inside any value; a `$ref` literal there has no other keys than `name`.
