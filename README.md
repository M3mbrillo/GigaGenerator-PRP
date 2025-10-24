# 🔐 Deterministic Unique Code Generator (AES-PRP + PostgreSQL)

This project implements a **deterministic unique code generator** based on a **Pseudo-Random Permutation (PRP)** using **AES-ECB**, with **PostgreSQL** as the persistence layer and **multi-threaded** execution for high performance.

The system can generate **millions of unique codes** reproducibly and detect potential **collisions** through database constraints.

---

## 🚀 Features

- 🔄 **Deterministic and reproducible**  
  Given the same AES key and the same index range, the generated codes will always be identical.

- 🧩 **Collision detection**  
  Each input index is transformed into a unique AES-encrypted block; PostgreSQL's unique constraint ensures no duplicates.

- ⚡ **High performance, multi-threaded generation**  
  Each thread processes a distinct range of indices and performs bulk inserts for optimal throughput.

- 🧠 **Scalable and testable design**  
  Ideal for benchmarking PRP implementations, testing uniqueness, or generating reproducible ID sets.

---

## 🏗️ Project Structure

