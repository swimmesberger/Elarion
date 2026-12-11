-- create_schema: the schema of Billing.Application.Persistence.BillingDbContext, written by 'migration add --from-dbcontext'.

CREATE TABLE clients (
    id uuid NOT NULL,
    owner_id text NOT NULL,
    number text NOT NULL,
    name character varying(200) NOT NULL,
    email character varying(320) NOT NULL,
    created_at timestamp with time zone NOT NULL,
    CONSTRAINT pk_clients PRIMARY KEY (id)
);


CREATE TABLE invoices (
    id uuid NOT NULL,
    owner_id text NOT NULL,
    client_id uuid NOT NULL,
    number text NOT NULL,
    amount_cents bigint NOT NULL,
    currency character varying(3) NOT NULL,
    status text NOT NULL,
    due_date date NOT NULL,
    created_at timestamp with time zone NOT NULL,
    sent_at timestamp with time zone,
    overdue_notice_sent_at timestamp with time zone,
    CONSTRAINT pk_invoices PRIMARY KEY (id)
);


CREATE UNIQUE INDEX ix_clients_owner_id_number ON clients (owner_id, number);


CREATE UNIQUE INDEX ix_invoices_owner_id_number ON invoices (owner_id, number);


CREATE INDEX ix_invoices_owner_id_status_due_date ON invoices (owner_id, status, due_date);
