import {describe, expect, it} from "vitest"
import {z} from "zod"
import {createForm, createLabels, defaultLabels, validateWithSchema, type StandardSchemaLike} from "../src/index.js"

const labels = createLabels({locale: "en"})

// Spec 0119: the text a person reads for every failure the generated request schemas report.
describe("validation messages", () => {
  it.each<[string, z.ZodType, unknown, string]>([
    ["a missing value", z.string(), undefined, "Fill this in."],
    ["null", z.number(), null, "Fill this in."],
    ["an empty text", z.string().min(1), "", "Fill this in."],
    ["an empty text for a pattern", z.email(), "", "Fill this in."],
    ["an empty list", z.array(z.string()).min(1), [], "Fill this in."],
    ["a short text", z.string().min(3), "ab", "Use at least 3 characters."],
    ["a long text", z.string().max(200), "x".repeat(201), "Use at most 200 characters."],
    ["a small number", z.number().gte(1), 0, "Enter 1 or more."],
    ["a large number", z.number().lte(1500), 1501, "Enter 1,500 or less."],
    ["an exclusive lower bound", z.number().gt(0), 0, "Enter more than 0."],
    ["an exclusive upper bound", z.number().lt(10), 10, "Enter less than 10."],
    ["a small whole number", z.number().int().gte(1), 0, "Enter 1 or more."],
    ["a short list", z.array(z.string()).min(2), ["a"], "Choose at least 2."],
    ["a long list", z.array(z.string()).max(1), ["a", "b"], "Choose at most 1."],
    ["a fraction", z.number().int(), 1.5, "Enter a whole number."],
    ["a step", z.number().multipleOf(0.0001), 0.00015, "Enter a multiple of 0.0001."],
    ["an e-mail address", z.email(), "x", "Enter an e-mail address like name@example.com."],
    ["a web address", z.url(), "x", "Enter a web address like https://example.com."],
    ["a pattern", z.string().regex(/^[A-Z]{3}$/), "x", "This does not have the expected format."],
    ["an id", z.string().uuid(), "x", "This does not have the expected format."],
    ["an unknown option", z.enum(["a", "b"]), "c", "Choose one of the options."],
    ["a wrong type", z.number(), "x", "This value is not valid."],
    ["no member of a union", z.union([z.string(), z.number()]), true, "This value is not valid."],
  ])("words %s", async (_, schema, value, message) => {
    expect(await validateWithSchema(z.object({field: schema}), {field: value}, labels)).toEqual({field: [message]})
  })

  it("keeps the message a validation attribute sets", async () => {
    const schema = z.object({code: z.string().max(3, "Codes have three letters."), kind: z.enum(["a"], {message: "Pick a."})})
    expect(await validateWithSchema(schema, {code: "ABCD", kind: "x"}, labels))
      .toEqual({code: ["Codes have three letters."], kind: ["Pick a."]})
  })

  // The schema the generator writes for an upload member with limits.
  const upload = z.object({
    file: z.union([z.string(), z.instanceof(Blob)
      .refine((file) => file.size <= 5242880, {message: "The file is larger than the accepted 5242880 bytes.", params: {code: "upload.too_large", maxBytes: 5242880}})
      .refine((file) => file.type === "image/png", {message: "Files of this type …", params: {code: "upload.content_type", contentTypes: ["image/png", "image/webp"]}})]),
  })
  it("names an upload's limits as people read them", async () => {
    const file = (bytes: number, type: string) => ({file: new Blob([new Uint8Array(bytes)], {type})})
    expect(await validateWithSchema(upload, file(5242881, "image/png"), labels)).toEqual({file: ["The file is larger than 5 MB."]})
    expect(await validateWithSchema(upload, file(1, "text/plain"), labels))
      .toEqual({file: ["Files of this type are not accepted. Accepted: image/png, image/webp."]})
    expect(await validateWithSchema(upload, file(1, "image/png"), labels)).toEqual({})
  })

  it("takes the application's text, with the limit in its locale", async () => {
    const german = createLabels({locale: "de-DE", messages: {"elarion.validation.too-long": "Höchstens {max} Zeichen."}})
    expect(await validateWithSchema(z.object({note: z.string().max(2000)}), {note: "x".repeat(2001)}, german))
      .toEqual({note: ["Höchstens 2.000 Zeichen."]})
  })

  it("keeps the messages of a schema of another library", async () => {
    const other: StandardSchemaLike = {"~standard": {validate: () => ({issues: [{message: "own text", path: ["name"]}]})}}
    expect(await validateWithSchema(other, {}, labels)).toEqual({name: ["own text"]})
  })

  it("words a form's messages with the labels of the moment", async () => {
    let current = labels
    const form = createForm({initialValues: {name: ""}, schema: z.object({name: z.string().min(1)}), labels: () => current})
    await form.validate()
    expect(form.getSnapshot().errors).toEqual({name: ["Fill this in."]})
    current = createLabels({messages: {"elarion.validation.required": "Bitte ausfüllen."}})
    await form.validate()
    expect(form.getSnapshot().errors).toEqual({name: ["Bitte ausfüllen."]})
  })

  it("has the eighteen texts of the specification", () => {
    expect(Object.keys(defaultLabels).filter((key) => key.startsWith("elarion.validation."))).toHaveLength(18)
  })
})
