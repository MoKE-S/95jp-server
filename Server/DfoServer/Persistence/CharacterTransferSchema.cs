using System.Security.Cryptography;
using System.Text;

namespace DfoServer.Persistence;

// 建角/保存/完整库存事务闭包；其余玩法与运行装配仍须迁移。
internal static class CharacterTransferSchema
{
    internal const int PhysicalRevision = 10;
    internal const string Scope = "character_transfer_assets";
    internal const string SourceObjectsSha256 = "150f1e1bdcb5e22f7f2d234caeac700308f8751779559aa2b1dd71dff9ba5c27";
    internal static readonly (string Name, string Sha, string Columns, int ForeignKeys, int Indexes, string Alias, string Ddl)[] Sources =
    [
        ("auction_gold_deliveries","223a92e8ede87a5cb25aac96e22d3cf5db30e2cb5c6383a8e33519ddb186361e","source_key,recipient_id,recipient_account,total_gold,claimed_gold,pending_gold,remaining_gold,voided_gold,active_mail_id,revision",3,3,"", """
            CREATE TABLE auction_gold_deliveries(
              __r95_rowid BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              source_key LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin,
              recipient_id BIGINT NOT NULL,
              recipient_account VARBINARY(192) NOT NULL,
              total_gold BIGINT NOT NULL CHECK(total_gold BETWEEN 1 AND 2147483647),
              claimed_gold BIGINT NOT NULL DEFAULT 0 CHECK(claimed_gold>=0),
              pending_gold BIGINT NOT NULL CHECK(pending_gold BETWEEN 0 AND 2147483647),
              remaining_gold BIGINT NOT NULL CHECK(remaining_gold>=0),
              voided_gold BIGINT NOT NULL DEFAULT 0 CHECK(voided_gold>=0),
              active_mail_id BIGINT UNIQUE,
              revision BIGINT NOT NULL DEFAULT 0 CHECK(revision>=0),
              FOREIGN KEY(recipient_id,recipient_account) REFERENCES characters(id,account) ON DELETE CASCADE,
              CHECK(total_gold=claimed_gold+pending_gold+remaining_gold+voided_gold),
              CHECK((pending_gold>0 AND active_mail_id IS NOT NULL) OR (pending_gold=0 AND remaining_gold=0 AND active_mail_id IS NULL)),
              FOREIGN KEY(active_mail_id) REFERENCES mailbox_messages(mail_id),
              UNIQUE KEY __r95_source_key(source_key)
            ) ENGINE=InnoDB
            """),
        ("auction_listings","3ffd0d97ea726ab20f14762946001c0c671417d89767b85cc16452a25c90af33","listing_id,seller_character_id,seller_name,item_template_id,item_kind,item_count,item_entry,starting_price,buyout_price,current_bid,current_bidder_character_id,state,posted_at_unix,expires_at_unix,settled_at_unix,deposit_gold,custody_source,price_currency",0,3,"listing_id", """
            CREATE TABLE auction_listings(
              listing_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              seller_character_id BIGINT,
              seller_name LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin NOT NULL,
              item_template_id BIGINT NOT NULL CHECK(item_template_id BETWEEN 0 AND 2147483647),
              item_kind BIGINT NOT NULL CHECK(item_kind BETWEEN 0 AND 255),
              item_count BIGINT NOT NULL CHECK(item_count BETWEEN 1 AND 2147483647),
              item_entry LONGBLOB NOT NULL CHECK(OCTET_LENGTH(item_entry)>0),
              starting_price BIGINT NOT NULL CHECK(starting_price BETWEEN 0 AND 2147483647),
              buyout_price BIGINT NOT NULL CHECK(buyout_price BETWEEN -1 AND 2147483647),
              current_bid BIGINT NOT NULL DEFAULT 0 CHECK(current_bid BETWEEN 0 AND 2147483647),
              current_bidder_character_id BIGINT,
              state BIGINT NOT NULL CHECK(state BETWEEN 0 AND 3),
              posted_at_unix BIGINT NOT NULL CHECK(posted_at_unix>=0),
              expires_at_unix BIGINT NOT NULL CHECK(expires_at_unix>=posted_at_unix),
              settled_at_unix BIGINT,
              deposit_gold BIGINT NOT NULL DEFAULT 0 CHECK(deposit_gold BETWEEN 0 AND 2147483647),
              custody_source BIGINT NOT NULL DEFAULT 0 CHECK(custody_source IN (0,1)),
              price_currency BIGINT NOT NULL DEFAULT 0 CHECK(price_currency=custody_source)
            ) ENGINE=InnoDB
            """),
        ("mailbox_sent_gold","fe1b2dd8095aa5b6ef2ec98e0aee343168f13c81f93419052cbf47dca6c50de3","character_id,day,amount",1,0,"character_id", """
            CREATE TABLE mailbox_sent_gold(
              character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
              day BIGINT NOT NULL,
              amount BIGINT NOT NULL CHECK(amount BETWEEN 0 AND 9223372036854775807),
              FOREIGN KEY(character_id) REFERENCES characters(id)
            ) ENGINE=InnoDB
            """),
    ];
    internal static string[] Indexes =>
    [
        """
        CREATE INDEX auction_gold_deliveries_recipient ON auction_gold_deliveries(recipient_id,recipient_account)
        """,
        """
        CREATE INDEX auction_listings_expiry ON auction_listings(state,expires_at_unix)
        """,
        """
        CREATE INDEX auction_listings_seller ON auction_listings(seller_character_id,state)
        """,
        """
        CREATE INDEX auction_listings_template ON auction_listings(state,item_template_id,listing_id)
        """,
    ];
    internal static string[] Triggers =>
    [
        """
        CREATE TRIGGER read_auction_listings_insert AFTER INSERT ON auction_listings FOR EACH ROW BEGIN IF NOT (NEW.listing_id BETWEEN 1 AND 2147483647) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
        """
        CREATE TRIGGER read_auction_listings_update BEFORE UPDATE ON auction_listings FOR EACH ROW BEGIN IF NOT (NEW.listing_id BETWEEN 1 AND 2147483647) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Original identity range rejected'; END IF; END
        """,
    ];
    internal static string[] Tables => [.. CharacterGrowthSchema.Tables, .. Sources.Select(s => s.Ddl), .. Indexes];
    internal static string MappingSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
        Tables.Concat(CharacterReadSchema.Triggers).Concat(CharacterWriteSchema.Triggers).Concat(CharacterGrowthSchema.Triggers).Concat(Triggers).Append(CharacterDirectorySchema.InsertGuard).Append(CharacterDirectorySchema.UpdateGuard).Append(AccountSchemaDefinition.CreateMetadata)))));
}
