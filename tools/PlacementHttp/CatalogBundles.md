# #155 slice 2: stack stamps and saved characters as catalog bundles (disabled)

Code: `KingdomStackServer.Api/Publishing/CatalogBundles.cs`, `KingdomStackServer.Api/AzureBlobProxyService.Catalog.cs`, one dispatch line in each of the 14 stamp and character methods of `AzureBlobProxyService`, and the extracted helpers `StackStampLibrary.ToSource` and `CharacterLibrary.ToWorldCharacter` (the legacy loaders call them, so their output is unchanged). Ordinary start-up never composes `CatalogSources`, so every stamp and character path stays on the legacy stores.

```sh
dotnet run -c Release --project tools/PlacementHttp -- --catalog-bundles
```

## Behaviour when composed

- A bundle is a stamp or character: its stored document plus named sidecars (`preview.png`, `thumbnail.png`, `sprites.png`, `sprites.json`). Each change is one catalog transaction over the bundle's listing row and, when the placement input changes, the registry's source row. New files are staged create-only by digest before the transaction. A document never names a sidecar that is not committed with it, and a sprite manifest never names a missing sheet.
- The source row the registry reads holds exactly what the legacy loaders compute: `StackStampSource` for stamps and `WorldCharacter` for characters. A sprite-only change leaves the source row untouched, so publication tickets stay valid. A definition or name change invalidates them.
- Legacy semantics are kept: create over an existing id answers 409, update of a missing bundle answers 404, updates require an ETag, a mismatched `If-Match` answers 412, delete returns whether anything existed, and list paging and search/tag filters behave as before (the continuation token is the last id). The client ETag is the document revision. Sprite-only changes keep it, as the legacy store keeps `definition.json`'s ETag when only sprite files change.
- Losing a race between hosts after the If-Match check answers 409. A frozen or rotated route answers 409. Reads continue while frozen.
- Preview, thumbnail and sprite URLs in responses are API routes and resolve to the committed bytes in catalog mode.

## What the checks prove (real API pipeline over HTTP)

1. Legacy parity: 29 responses covering stamp and character create, duplicate name, get, list, search/tag, update, stale If-Match 412, preview, thumbnail, sprites, delete and repeat delete match an ordinary legacy host.
2. Two hosts create, read and list through the catalog. Every URL in the response resolves. The legacy stores are never called.
3. Signed-out requests answer 401 and other owners 404 for every read and write. Nothing is written.
4. A write that loses the race between hosts answers 409. An old ETag answers 412. The winner's definition and preview stay together.
5. A stamp update and a sprite update whose transaction never applies leave the previous definition with its preview, and the previous manifest with its sheet.
6. A frozen route answers 409 for every write, including sprites and deletes. Reads continue, and writes resume after reopening.
7. The registry previews and publishes a game whose stamp and character were written as bundles. A sprite update keeps the ticket valid. A character or stamp change invalidates it (409).
8. Deleting a character removes its definition, thumbnail, sprites and registry source in one transaction. Previews that need it answer 404.
9. A restarted host lists exactly the committed bundles.
10. Replaying the ordered log reproduces every bundle listing and source row.

## Limits

- List and name-existence checks read every live document of the owner's kind, as the legacy store does.
- The slice-1 integration items (durable client retry identity and machine-readable outcomes, atomic rename/copy handshake, legacy URLs in game responses) are still carried to the integration acceptance gate.
