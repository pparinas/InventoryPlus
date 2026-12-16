-- Run this whole file once in the Supabase SQL Editor before using the Staff page.
-- Adds employees with a daily rate, a full/half-day work calendar, and paying
-- an employee (which marks their days paid and adds a Salaries expense to OPEX).
-- Safe to re-run. Row level security is turned on for both tables below.

create table if not exists public.employees (
  guid uuid primary key default gen_random_uuid(),
  owner_guid uuid not null default auth.uid(),
  name text not null,
  daily_rate double precision not null default 0,
  is_archived boolean not null default false,
  created_at timestamptz not null default now()
);
alter table public.employees enable row level security;
drop policy if exists "Owner manages own rows" on public.employees;
create policy "Owner manages own rows" on public.employees
  for all using (owner_guid = auth.uid()) with check (owner_guid = auth.uid());
create index if not exists employees_owner_idx on public.employees (owner_guid);

-- One row per employee per day worked. rate is the daily rate when the day was
-- marked, so changing someone's rate later doesn't change past pay.
create table if not exists public.work_days (
  guid uuid primary key default gen_random_uuid(),
  owner_guid uuid not null default auth.uid(),
  employee_id uuid not null references public.employees(guid),
  date date not null,
  kind text not null check (kind in ('full', 'half')),
  rate double precision not null,
  amount double precision not null,
  paid_opex_id uuid,
  unique (employee_id, date)
);
alter table public.work_days enable row level security;
drop policy if exists "Owner manages own rows" on public.work_days;
create policy "Owner manages own rows" on public.work_days
  for all using (owner_guid = auth.uid()) with check (owner_guid = auth.uid());
create index if not exists work_days_owner_date_idx on public.work_days (owner_guid, date);

-- Pays every unpaid day up to p_through in one step: marks the days paid and
-- adds one Salaries expense to OPEX. Returns the amount paid (0 if nothing was owed).
create or replace function public.pay_employee(p_employee_id uuid, p_through date, p_opex_guid uuid, p_name text)
returns double precision
language plpgsql
security invoker
set search_path = public
as $$
declare
  v_owner uuid := auth.uid();
  v_total double precision;
begin
  if v_owner is null then raise exception 'Not signed in'; end if;

  with paid as (
    update work_days set paid_opex_id = p_opex_guid
    where owner_guid = v_owner and employee_id = p_employee_id
      and paid_opex_id is null and date <= p_through
    returning amount
  )
  select coalesce(sum(amount), 0) into v_total from paid;

  if v_total <= 0 then return 0; end if;

  insert into opex (guid, owner_guid, name, category, amount, date, note, is_recurring, recurrence, is_archived)
  values (p_opex_guid, v_owner, p_name, 'Salaries', v_total, now(), 'Paid from the Staff page', false, 'None', false);

  return v_total;
end;
$$;
