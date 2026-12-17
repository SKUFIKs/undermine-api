using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddServerAuthKeysAndProofs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "server_auth_keys",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    server_id = table.Column<long>(type: "bigint", nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    public_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    algorithm = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    label = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<long>(type: "bigint", nullable: false),
                    created_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    revoked_at = table.Column<long>(type: "bigint", nullable: true),
                    revoked_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_server_auth_keys", x => x.id);
                    table.ForeignKey(
                        name: "FK_server_auth_keys_server_manifests_server_id",
                        column: x => x.server_id,
                        principalTable: "server_manifests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "server_proof_signing_keys",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    kid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    algorithm = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    private_key_pkcs8 = table.Column<string>(type: "text", nullable: false),
                    public_key_spki = table.Column<string>(type: "text", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    created_at = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_server_proof_signing_keys", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "server_proofs",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    jti = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    server_id = table.Column<long>(type: "bigint", nullable: false),
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    key_fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    nonce = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    issued_at = table.Column<long>(type: "bigint", nullable: false),
                    expires_at = table.Column<long>(type: "bigint", nullable: false),
                    consumed_at = table.Column<long>(type: "bigint", nullable: true),
                    token_version = table.Column<int>(type: "integer", nullable: false),
                    role = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_server_proofs", x => x.id);
                    table.ForeignKey(
                        name: "FK_server_proofs_server_manifests_server_id",
                        column: x => x.server_id,
                        principalTable: "server_manifests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_server_proofs_user_accounts_user_id",
                        column: x => x.user_id,
                        principalTable: "user_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_server_auth_keys_created_at",
                table: "server_auth_keys",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_server_auth_keys_fingerprint",
                table: "server_auth_keys",
                column: "fingerprint",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_server_auth_keys_server_id_is_active",
                table: "server_auth_keys",
                columns: new[] { "server_id", "is_active" });

            migrationBuilder.CreateIndex(
                name: "IX_server_proof_signing_keys_kid",
                table: "server_proof_signing_keys",
                column: "kid",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_server_proofs_expires_at",
                table: "server_proofs",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_server_proofs_jti",
                table: "server_proofs",
                column: "jti",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_server_proofs_server_id_nonce",
                table: "server_proofs",
                columns: new[] { "server_id", "nonce" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_server_proofs_user_id_expires_at",
                table: "server_proofs",
                columns: new[] { "user_id", "expires_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "server_auth_keys");

            migrationBuilder.DropTable(
                name: "server_proof_signing_keys");

            migrationBuilder.DropTable(
                name: "server_proofs");
        }
    }
}
