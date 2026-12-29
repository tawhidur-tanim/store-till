# Store till: specification

500 shops and 2,500 tills. Tills keep selling when the network fails, each sale reaches head office once, and support can find out why a till's cash is wrong.

## One sale, once

```mermaid
flowchart LR
    save[Till saves the sale<br>with its own id] --> send[Sends it]
    send --> new{Id seen before?}
    new -- no --> store[Store it]
    new -- yes --> reply[Reply: stored]
    store --> reply
    reply --> mark[Till marks it sent]
    send -. no reply .-> send
```

- The sale is on the till's disk before the customer is told it is paid.
- One bad sale doesn't hold up the others. If a whole batch is rejected, the till sends its sales one at a time and sets the bad one aside.
- When head office is busy, the till waits as long as it is told, up to ten minutes, plus a few random seconds.
- Refunds are made on the till that sold the item.
- No refund for more than was sold, even if two arrive together. One already paid out offline is kept as an exception and counted in the till's cash.

## Stock

- An item has no stock until it is counted.
- A sale or refund happened at the earlier of the till's time and head office's. It changes stock only if that is after the count. A delivery counts if it arrived after the count.
- A sale sent twice comes off once. Stock can go below zero, because a till never refuses a sale over it.
- A refund adds stock only if the item goes back on the shelf.

## Lock order

One transaction, always in this order, so two saves can't wait for each other:

1. The shop's lock (`sp_getapplock`). After 5 seconds the till is told to try again.
2. `sales`, or the count or delivery form
3. `sale_lines`, or the form's lines
4. `stock`
5. `daily_items`

Big batches are saved in parts, so one till can't hold up its shop. The nightly check of the daily totals and `fill-totals` only lock `daily_items`.

## Signing in

- **Tills** swap a one-time code for their own key. The till encrypts it with Windows and SQL Server keeps only a hash. One till can be blocked without touching the others.
- A till can only send its own sales and see its own store's cash. Head office takes the store and till from the key.
- **Head office staff** use ASP.NET Core Identity. Support can look. Admin can also set up and block tills, change shop staff, count stock and book in deliveries.
- **Shop staff** use a number and a six-digit PIN, which works offline. Five wrong PINs lock the number for five minutes. Every refund needs a manager's PIN. Someone taken off the list can still use a till that is offline or already signed in.

Someone who controls a till's PC could guess the PINs, so head office relies on the till's key, not the PINs.
