# Manga typesetting reference

User-supplied Thai print-edition photographs, reviewed 2026-10-01. Use these
examples when changing caption placement, passage grouping or caption style.
The user authorized screen QA after the reference-based fixes on 2026-10-01,
then resumed live screen QA and included flicker fixes on 2026-10-08.

The subsequent [Auto layout redesign](auto-layout-redesign.md) is a design for
review, requested after live QA exposed remaining placement and translation
failures. It preserves passage context and individual visual blocks separately.

## Reference index

The originals are in `C:/Users/magic/Downloads/`. These are visual references;
they do not establish translation accuracy against the Japanese source or
identify the exact typefaces. Perspective, curved paper and blur make absolute
font-size measurements unreliable.

| Photograph | Visible example |
| --- | --- |
| `9c22fce6-1b80-4e89-a3a2-4cc96dbdf160.jpg` | Connected bubbles with a centered text block in each lobe; short and long clauses occupy different amounts of space. |
| `c2da1a27-01e6-46f0-9144-82ba96416ff4.jpg` | A three-lobe dialogue chain; ordinary dialogue and rectangular text containers remain distinct. |
| `7dd1b9ec-9f20-4f36-b14e-f37dd7d62418.jpg` | Large outlined speech over artwork; narration continues through several separately placed blocks and panels. |
| `62a6bcdc-7001-430b-a146-0504807bd262.jpg` | Similar body lettering across connected lobes, with heavier, larger lettering for emphatic statements. |
| `fda9ecbe-bc75-4d7f-bf28-997cc7db02c6.jpg` | A large short reaction, smaller asides and ordinary dialogue have different visual emphasis. |
| `a48a9606-430c-47cc-bed5-ce11127b6cec.jpg` | A large location title sits directly over detailed artwork with a light halo around the lettering. |
| `c232d0db-7492-4a3f-9835-21b0ab4ba02d.jpg` | Outlined free-standing speech on textured and dark artwork; a three-part bubble chain preserves separate blocks. |
| `e54c3ea5-e6c2-4a9f-a1d3-46fb086adf82.jpg` | Dark narration uses dark letter interiors with a light outline; upper and lower text blocks retain the illustrated inset between them. |
| `ed240cf5-2312-4861-8390-e4229caafb80.jpg` | Connected round and angular lobes, narrow narration boxes, small reactions and larger dialogue coexist. |

## Application targets inferred from the references

The active goal's six attachments were also inspected on 2026-10-08. They are
under `C:/Users/magic/.codex/attachments/cbe246f5-984f-430f-8c1a-c2c50632ccdd/`.
Keep their perspective and paper curvature in mind when comparing relative size.

| Attachment | Visible example |
| --- | --- |
| `image-1.jpg` | A three-part chain, a heavier threat, narrow dialogue and outlined lettering over art. |
| `image-2.jpg` | A large location title with a light halo over detailed artwork. |
| `image-3.jpg` | Connected clauses at body size, separate small asides and a larger short reaction. |
| `image-4.jpg` | Round/angular two- and three-lobe chains, with stronger lettering for emphatic dialogue. |
| `image-5.jpg` | Separate blocks of one thought, outlined free-standing speech and dark narration beside an illustrated inset. |
| `image-6.jpg` | Right-to-left and diagonal connected lobes with centered blocks and breathing room. |

- **Dark and textured backgrounds:** Keep captions near their source passage.
  Choose foreground and outline together using the background across the whole
  caption. Preserve faces, panel borders and illustrated insets. A source cover
  should conceal the source-text footprint while retaining surrounding artwork.
- **Narration:** Keep a continuous thought coherent during translation while
  retaining its separate visual blocks and reading order. An illustration or
  blank gap between blocks can be intentional. Recover missing text before
  deciding how many caption blocks to present.
- **Chained bubbles:** Translate connected clauses with shared context, then
  place each clause in its associated lobe. Follow the source reading order,
  including right-to-left chains and top-to-bottom chains. Fit each lobe's safe
  interior, keeping its neck, border and tail clear. Use a consistent body size
  across the chain unless the source deliberately changes emphasis.
- **Auto sizing:** Use the container's available interior with breathing room
  and balanced line lengths. A short ordinary clause can remain at body size;
  reaction size should reflect emphasis as well as available space. Preserve
  Thai marks and avoid breaking inside a Thai grapheme cluster.
- **Special lettering:** Preserve the role of a title, shout, aside or sound
  effect through weight, relative size, outline and position. Give required
  effects translated lettering near the action, with emphasis appropriate to
  their role. The photographs alone do not identify an exact replacement font.

## Acceptance for a changed passage

Check that every required source clause is recognized, its translation preserves
the combined meaning, and each caption remains associated with the correct
visual block. Inspect containment, Thai marks, line breaks, contrast and artwork
preservation at reading size. Use a margin caption when local placement cannot
remain readable while preserving the artwork. Record recognition, translation
and placement results separately; a caption fitting its container establishes
only placement quality. A saved-capture replay does not replace live screen QA.
