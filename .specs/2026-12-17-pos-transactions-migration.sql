-- Run this whole file once in the Supabase SQL Editor BEFORE deploying the
-- app version that uses it: the POS saves sales through record_cart_sale.
-- Adds: one transaction + receipt number per cart, returns, cashier names,
-- register open/close, utang payments, barcodes, product cost, restocking.
-- Safe to re-run.

-- ── 1. Sales: group a cart's lines into one numbered transaction ──────────
alter table public.sales
  add column if not exists transaction_id uuid,
  add column if not exists receipt_no integer,
  add column if not exists unit_price double precision,
  add column if not exists cashier_name text not null default '',
  add column if not exists refund_of uuid;

create index if not exists sales_owner_transaction_idx on public.sales (owner_guid, transaction_id);

-- ── 2. Products: barcode, and cost for products sold without ingredients ──
alter table public.products
  add column if not exists barcode text not null default '',
  add column if not exists cost_price double precision not null default 0;

-- ── 3. Per-owner receipt counter ─────────────────────────────────────────
create table if not exists public.receipt_counters (
  owner_guid uuid primary key default auth.uid(),
  last_no integer not null default 0
);
alter table public.receipt_counters enable row level security;
drop policy if exists "Owner manages own receipt counter" on public.receipt_counters;
create policy "Owner manages own receipt counter" on public.receipt_counters
  for all using (owner_guid = auth.uid()) with check (owner_guid = auth.uid());

-- ── 4. Record a whole cart atomically ────────────────────────────────────
-- p_lines: json array of sale lines (snake_case keys). p_stock: json array of
-- {kind: 'ingredient'|'product', id, qty}; qty > 0 takes stock, < 0 returns it.
-- Retrying a transaction that already saved changes nothing and returns its
-- receipt number, so the app can safely resend carts saved while offline.
create or replace function public.record_cart_sale(p_transaction_id uuid, p_lines text, p_stock text)
returns integer
language plpgsql
security invoker
set search_path = public
as $$
declare
  v_owner uuid := auth.uid();
  v_no integer;
begin
  if v_owner is null then
    raise exception 'Not signed in';
  end if;

  select receipt_no into v_no
  from sales
  where owner_guid = v_owner and transaction_id = p_transaction_id
  limit 1;
  if found then
    return v_no;
  end if;

  insert into receipt_counters as c (owner_guid, last_no) values (v_owner, 1)
  on conflict (owner_guid) do update set last_no = c.last_no + 1
  returning last_no into v_no;

  insert into sales (guid, owner_guid, transaction_id, receipt_no, product_id, product_name,
                     quantity_sold, unit_price, total_amount, tax_amount, profit_amount, date,
                     note, payment_method, customer_name, discount_amount, discount_type,
                     cashier_name, refund_of, is_voided)
  select l.guid, v_owner, p_transaction_id, v_no, l.product_id, l.product_name,
         l.quantity_sold, l.unit_price, l.total_amount, l.tax_amount, l.profit_amount, l.date,
         coalesce(l.note, ''), coalesce(l.payment_method, 'Cash'), coalesce(l.customer_name, ''),
         coalesce(l.discount_amount, 0), coalesce(l.discount_type, 'None'),
         coalesce(l.cashier_name, ''), l.refund_of, false
  from jsonb_to_recordset(p_lines::jsonb) as l(
    guid uuid, product_id uuid, product_name text, quantity_sold integer,
    unit_price double precision, total_amount double precision, tax_amount double precision,
    profit_amount double precision, date timestamptz, note text, payment_method text,
    customer_name text, discount_amount double precision, discount_type text,
    cashier_name text, refund_of uuid);

  -- Relative updates, summed per item, so two devices selling at once can't overwrite each other.
  update ingredients i set stock = i.stock - s.qty
  from (select id, sum(qty) as qty
        from jsonb_to_recordset(p_stock::jsonb) as x(kind text, id uuid, qty double precision)
        where kind = 'ingredient' group by id) s
  where i.guid = s.id and i.owner_guid = v_owner;

  update products p set stock_count = greatest(0, p.stock_count - s.qty)
  from (select id, sum(qty) as qty
        from jsonb_to_recordset(p_stock::jsonb) as x(kind text, id uuid, qty double precision)
        where kind = 'product' group by id) s
  where p.guid = s.id and p.owner_guid = v_owner;

  return v_no;
end;
$$;

-- ── 5. Cashiers (names + their own 4-digit PIN, under the owner's login) ──
create table if not exists public.cashiers (
  guid uuid primary key default gen_random_uuid(),
  owner_guid uuid not null default auth.uid(),
  name text not null,
  pin_hash text not null default '',
  is_archived boolean not null default false,
  created_at timestamptz not null default now()
);

-- ── 6. Register open / close ─────────────────────────────────────────────
create table if not exists public.register_shifts (
  guid uuid primary key default gen_random_uuid(),
  owner_guid uuid not null default auth.uid(),
  cashier_name text not null default '',
  opened_at timestamptz not null default now(),
  opening_cash double precision not null default 0,
  closed_at timestamptz,
  expected_cash double precision,
  counted_cash double precision,
  note text not null default ''
);

-- ── 7. Utang payments (credit sales are sales with payment_method 'Utang') ─
create table if not exists public.credit_payments (
  guid uuid primary key default gen_random_uuid(),
  owner_guid uuid not null default auth.uid(),
  customer_name text not null,
  amount double precision not null,
  payment_method text not null default 'Cash',
  cashier_name text not null default '',
  note text not null default '',
  date timestamptz not null default now()
);

-- ── 8. Restock records ───────────────────────────────────────────────────
create table if not exists public.stock_purchases (
  guid uuid primary key default gen_random_uuid(),
  owner_guid uuid not null default auth.uid(),
  item_kind text not null check (item_kind in ('ingredient', 'product')),
  item_id uuid not null,
  item_name text not null default '',
  quantity double precision not null,
  total_cost double precision not null default 0,
  supplier text not null default '',
  note text not null default '',
  date timestamptz not null default now()
);

-- Owner-only access on every new table.
do $$
declare t text;
begin
  foreach t in array array['cashiers', 'register_shifts', 'credit_payments', 'stock_purchases'] loop
    execute format('alter table public.%I enable row level security', t);
    execute format('drop policy if exists "Owner manages own rows" on public.%I', t);
    execute format('create policy "Owner manages own rows" on public.%I for all using (owner_guid = auth.uid()) with check (owner_guid = auth.uid())', t);
    execute format('create index if not exists %I on public.%I (owner_guid)', t || '_owner_idx', t);
  end loop;
end $$;

-- Restock: adds stock and moves the cost to the weighted average, in one step.
-- A total cost of 0 means "unknown" and leaves the cost as it was.
create or replace function public.record_stock_purchase(
  p_guid uuid, p_kind text, p_item_id uuid, p_item_name text,
  p_quantity double precision, p_total_cost double precision, p_supplier text, p_note text)
returns void
language plpgsql
security invoker
set search_path = public
as $$
declare
  v_owner uuid := auth.uid();
begin
  if v_owner is null then raise exception 'Not signed in'; end if;
  if p_quantity <= 0 then raise exception 'Quantity must be more than 0'; end if;

  insert into stock_purchases (guid, owner_guid, item_kind, item_id, item_name, quantity, total_cost, supplier, note)
  values (p_guid, v_owner, p_kind, p_item_id, coalesce(p_item_name, ''), p_quantity, coalesce(p_total_cost, 0),
          coalesce(p_supplier, ''), coalesce(p_note, ''))
  on conflict (guid) do nothing;
  if not found then return; end if;  -- already recorded (retry)

  if p_kind = 'ingredient' then
    update ingredients
    set cost_per_unit = case when coalesce(p_total_cost, 0) <= 0 then cost_per_unit
                             else (greatest(stock, 0) * cost_per_unit + p_total_cost) / (greatest(stock, 0) + p_quantity) end,
        stock = greatest(stock, 0) + p_quantity
    where guid = p_item_id and owner_guid = v_owner;
  else
    update products
    set cost_price = case when coalesce(p_total_cost, 0) <= 0 then cost_price
                          else (greatest(stock_count, 0) * cost_price + p_total_cost) / (greatest(stock_count, 0) + p_quantity) end,
        stock_count = greatest(stock_count, 0) + p_quantity
    where guid = p_item_id and owner_guid = v_owner;
  end if;
end;
$$;

-- ── 9. Security check for the older tables ───────────────────────────────
-- The app talks to the database straight from the browser, so row level
-- security is the only thing keeping each shop's data private. Run this and
-- make sure rowsecurity is true for every table, and that the policies limit
-- rows to owner_guid = auth.uid() (except what the public QR menu must read).
-- select tablename, rowsecurity from pg_tables where schemaname = 'public' order by 1;
-- select tablename, policyname, cmd, qual from pg_policies where schemaname = 'public' order by 1, 2;
