import sqlite3
import os

def show_indices():
    db_path = "screener_cache.db"
    if not os.path.exists(db_path):
        print(f"Database not found at {os.path.abspath(db_path)}.")
        return
            
    conn = sqlite3.connect(db_path)
    cursor = conn.cursor()
    cursor.execute("SELECT id, name, symbol, csv_url FROM indices ORDER BY name ASC")
    rows = cursor.fetchall()
    print(f"Total indices found: {len(rows)}")
    for r in rows:
        print(f"ID: {r[0]}, Name: '{r[1]}', Symbol: '{r[2]}', URL: '{r[3]}'")
    conn.close()

if __name__ == "__main__":
    show_indices()
