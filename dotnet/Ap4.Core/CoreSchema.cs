// Core database: login/users, customers, settings, LINE. Modules keep their own databases.
// Append only. Versions match the former SQLite files, so SqliteImport can bring their data over.
namespace Ap4.Core;

public static class CoreSchema
{
    public static readonly string[] Migrations =
    [
        """"
        CREATE TABLE users (
          id BIGINT IDENTITY(1,1) PRIMARY KEY,
          username NVARCHAR(200) COLLATE Latin1_General_100_CI_AS NOT NULL UNIQUE,
          password_hash NVARCHAR(MAX) NOT NULL,
          display_name NVARCHAR(MAX) NOT NULL DEFAULT '',
          role NVARCHAR(20) NOT NULL DEFAULT 'user' CHECK (role IN ('admin','user')),
          active BIGINT NOT NULL DEFAULT 1,
          created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
        );
        CREATE TABLE sessions (
          token NVARCHAR(200) NOT NULL PRIMARY KEY,
          user_id BIGINT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          expires_at BIGINT NOT NULL
        );
        CREATE TABLE customers (
          id BIGINT IDENTITY(1,1) PRIMARY KEY,
          name NVARCHAR(400) NOT NULL,
          nickname NVARCHAR(MAX) NOT NULL DEFAULT '',
          phone NVARCHAR(MAX) NOT NULL DEFAULT '',
          id_card NVARCHAR(MAX) NOT NULL DEFAULT '',
          address NVARCHAR(MAX) NOT NULL DEFAULT '',
          note NVARCHAR(MAX) NOT NULL DEFAULT '',
          created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120)),
          updated_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
        );
        CREATE INDEX customers_name ON customers(name);
        CREATE TABLE modules (
          id NVARCHAR(200) NOT NULL PRIMARY KEY,
          enabled BIGINT NOT NULL DEFAULT 1,
          installed_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
        );
        """",
        """"
        CREATE TABLE settings ([key] NVARCHAR(200) NOT NULL PRIMARY KEY, value NVARCHAR(MAX) NOT NULL);
        CREATE TABLE customer_line (
          customer_id BIGINT NOT NULL PRIMARY KEY REFERENCES customers(id) ON DELETE CASCADE,
          line_user_id NVARCHAR(200) NOT NULL,
          display_name NVARCHAR(MAX) NOT NULL DEFAULT '',
          active BIGINT NOT NULL DEFAULT 1,          -- 0 after the user blocks/unfollows the bot
          linked_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
        );
        CREATE INDEX customer_line_user ON customer_line(line_user_id);
        CREATE TABLE line_link_codes (
          code NVARCHAR(100) NOT NULL PRIMARY KEY,
          customer_id BIGINT NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
          expires_at BIGINT NOT NULL
        );
        CREATE TABLE line_messages (
          id BIGINT IDENTITY(1,1) PRIMARY KEY,
          customer_id BIGINT,
          line_user_id NVARCHAR(200),
          module NVARCHAR(MAX) NOT NULL DEFAULT '',
          ref NVARCHAR(200) NOT NULL DEFAULT '',               -- e.g. receipt doc no
          kind NVARCHAR(MAX) NOT NULL DEFAULT '',              -- receipt | reminder | test | reply
          summary NVARCHAR(MAX) NOT NULL DEFAULT '',
          status NVARCHAR(20) NOT NULL DEFAULT 'ok',          -- ok | error
          error NVARCHAR(MAX) NOT NULL DEFAULT '',
          created_by NVARCHAR(MAX) NOT NULL DEFAULT '',
          created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
        );
        """",
        """"
        ALTER TABLE customers ADD rent_type NVARCHAR(MAX) NOT NULL DEFAULT '';
        -- กลุ่มลูกค้าตามโมดูล เช่น ',rental,rooms,' (รถเช่า + ห้องเช่า); modules declare their group in module.js
        ALTER TABLE customers ADD groups NVARCHAR(MAX) NOT NULL DEFAULT '';
        """",
    ];
}
