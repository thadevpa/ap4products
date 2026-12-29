// Core database: login/users, customers, settings, LINE. Modules keep their own databases.
// Same migrations as the Node version (versions must stay identical). Append only.
namespace Ap4.Core;

public static class CoreSchema
{
    public static readonly string[] Migrations =
    [
        """"
        CREATE TABLE users (
          id INTEGER PRIMARY KEY,
          username TEXT NOT NULL UNIQUE COLLATE NOCASE,
          password_hash TEXT NOT NULL,
          display_name TEXT NOT NULL DEFAULT '',
          role TEXT NOT NULL DEFAULT 'user' CHECK (role IN ('admin','user')),
          active INTEGER NOT NULL DEFAULT 1,
          created_at TEXT NOT NULL DEFAULT (datetime('now'))
        );
        CREATE TABLE sessions (
          token TEXT PRIMARY KEY,
          user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          expires_at INTEGER NOT NULL
        );
        CREATE TABLE customers (
          id INTEGER PRIMARY KEY,
          name TEXT NOT NULL,
          nickname TEXT NOT NULL DEFAULT '',
          phone TEXT NOT NULL DEFAULT '',
          id_card TEXT NOT NULL DEFAULT '',
          address TEXT NOT NULL DEFAULT '',
          note TEXT NOT NULL DEFAULT '',
          created_at TEXT NOT NULL DEFAULT (datetime('now')),
          updated_at TEXT NOT NULL DEFAULT (datetime('now'))
        );
        CREATE INDEX customers_name ON customers(name);
        CREATE TABLE modules (
          id TEXT PRIMARY KEY,
          enabled INTEGER NOT NULL DEFAULT 1,
          installed_at TEXT NOT NULL DEFAULT (datetime('now'))
        );
        """",
        """"
        CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE customer_line (
          customer_id INTEGER PRIMARY KEY REFERENCES customers(id) ON DELETE CASCADE,
          line_user_id TEXT NOT NULL,
          display_name TEXT NOT NULL DEFAULT '',
          active INTEGER NOT NULL DEFAULT 1,          -- 0 after the user blocks/unfollows the bot
          linked_at TEXT NOT NULL DEFAULT (datetime('now'))
        );
        CREATE INDEX customer_line_user ON customer_line(line_user_id);
        CREATE TABLE line_link_codes (
          code TEXT PRIMARY KEY,
          customer_id INTEGER NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
          expires_at INTEGER NOT NULL
        );
        CREATE TABLE line_messages (
          id INTEGER PRIMARY KEY,
          customer_id INTEGER,
          line_user_id TEXT,
          module TEXT NOT NULL DEFAULT '',
          ref TEXT NOT NULL DEFAULT '',               -- e.g. receipt doc no
          kind TEXT NOT NULL DEFAULT '',              -- receipt | reminder | test | reply
          summary TEXT NOT NULL DEFAULT '',
          status TEXT NOT NULL DEFAULT 'ok',          -- ok | error
          error TEXT NOT NULL DEFAULT '',
          created_by TEXT NOT NULL DEFAULT '',
          created_at TEXT NOT NULL DEFAULT (datetime('now'))
        );
        """",
        """"
        ALTER TABLE customers ADD COLUMN rent_type TEXT NOT NULL DEFAULT '';
        -- กลุ่มลูกค้าตามโมดูล เช่น ',rental,rooms,' (รถเช่า + ห้องเช่า); modules declare their group in module.js
        ALTER TABLE customers ADD COLUMN groups TEXT NOT NULL DEFAULT '';
        """",
    ];
}
