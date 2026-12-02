using Microsoft.Data.SqlClient;

namespace LineProductionWPF
{
    // Catatan / Kendala (dbo.line_note + dbo.line_note_item, DailyScheduler sql/019). Add-only: INSERT and SELECT.
    public static partial class SchedulerDb
    {
        /// <summary>All notes of one line for one day, oldest Jam kejadian first.</summary>
        public static List<LineNote> LoadNotes(DateTime tanggal, int lineProductionId)
        {
            var list = new List<LineNote>();
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "SELECT id, kind, jam_kejadian, barcode, occurrence, part_number, model, posisi_part, job_no, " +
                "       kategori, ng_qty, item_text, note_text, countermeasure, checker_name, context_barcode, context_occurrence " +
                "FROM dbo.line_note " +
                "WHERE tanggal = @tanggal AND line_production_id = @lp AND is_deleted = 0 " +
                "ORDER BY jam_kejadian, id";
            cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
            cmd.Parameters.AddWithValue("@lp", lineProductionId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new LineNote
                {
                    Id = r.GetInt32(0),
                    Kind = r.GetString(1),
                    JamKejadian = r.GetDateTime(2),
                    Barcode = r.IsDBNull(3) ? null : r.GetString(3),
                    Occurrence = r.IsDBNull(4) ? null : r.GetInt32(4),
                    PartNumber = r.IsDBNull(5) ? "" : r.GetString(5),
                    Model = r.IsDBNull(6) ? "" : r.GetString(6),
                    PosisiPart = r.IsDBNull(7) ? "" : r.GetString(7),
                    JobNo = r.IsDBNull(8) ? "" : r.GetString(8),
                    Kategori = r.IsDBNull(9) ? "" : r.GetString(9),
                    NgQty = r.IsDBNull(10) ? null : r.GetInt32(10),
                    ItemText = r.IsDBNull(11) ? "" : r.GetString(11),
                    NoteText = r.GetString(12),
                    Countermeasure = r.IsDBNull(13) ? "" : r.GetString(13),
                    CheckerName = r.GetString(14),
                    ContextBarcode = r.IsDBNull(15) ? null : r.GetString(15),
                    ContextOccurrence = r.IsDBNull(16) ? null : r.GetInt32(16)
                });
            }
            return list;
        }

        /// <summary>Saves one note and its item numbers in one transaction. Returns the new id.</summary>
        public static int InsertNote(DateTime tanggal, int lineProductionId, LineNote note, IList<int> items)
        {
            using var con = new SqlConnection(ConnectionString);
            con.Open();
            using SqlTransaction tx = con.BeginTransaction();

            int id;
            using (SqlCommand cmd = Command(con, tx,
                "INSERT INTO dbo.line_note (tanggal, line_production_id, kind, jam_kejadian, barcode, occurrence, " +
                "  part_number, model, posisi_part, job_no, kategori, ng_qty, item_text, note_text, countermeasure, " +
                "  context_barcode, context_occurrence, checker_name, windows_user, machine_name) " +
                "OUTPUT INSERTED.id " +
                "VALUES (@tanggal, @lp, @kind, @jam, @barcode, @occ, @pn, @model, @pos, @job, @kat, @ng, @items, @text, @cm, " +
                "  @ctxBarcode, @ctxOcc, @checker, @wuser, @machine)"))
            {
                cmd.Parameters.Add("@tanggal", System.Data.SqlDbType.Date).Value = tanggal.Date;
                cmd.Parameters.AddWithValue("@lp", lineProductionId);
                cmd.Parameters.AddWithValue("@kind", note.Kind);
                cmd.Parameters.Add("@jam", System.Data.SqlDbType.DateTime2).Value = note.JamKejadian;
                cmd.Parameters.AddWithValue("@barcode", (object?)note.Barcode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@occ", note.Barcode == null ? DBNull.Value : (object?)note.Occurrence ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@pn", DbText(note.PartNumber));
                cmd.Parameters.AddWithValue("@model", DbText(note.Model));
                cmd.Parameters.AddWithValue("@pos", DbText(note.PosisiPart));
                cmd.Parameters.AddWithValue("@job", DbText(note.JobNo == "-" ? "" : note.JobNo));
                cmd.Parameters.AddWithValue("@kat", DbText(note.Kategori));
                cmd.Parameters.AddWithValue("@ng", (object?)note.NgQty ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@items", DbText(note.ItemText));
                cmd.Parameters.AddWithValue("@text", note.NoteText);
                cmd.Parameters.AddWithValue("@cm", DbText(note.Countermeasure));
                cmd.Parameters.AddWithValue("@ctxBarcode", (object?)note.ContextBarcode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ctxOcc", note.ContextBarcode == null ? DBNull.Value : (object?)note.ContextOccurrence ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@checker", note.CheckerName);
                cmd.Parameters.AddWithValue("@wuser", Environment.UserName);
                cmd.Parameters.AddWithValue("@machine", Environment.MachineName);
                id = (int)cmd.ExecuteScalar()!;
            }

            if (items.Count > 0)
            {
                using SqlCommand cmd = Command(con, tx, "INSERT INTO dbo.line_note_item (line_note_id, sticker_no) VALUES (@id, @no)");
                cmd.Parameters.AddWithValue("@id", id);
                SqlParameter no = cmd.Parameters.Add("@no", System.Data.SqlDbType.Int);
                foreach (int n in items)
                {
                    no.Value = n;
                    cmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return id;
        }

        private static object DbText(string? value) =>
            string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();
    }
}
